using System.Collections.Concurrent;
using System.Data;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Orapmshms.Models;
using Orapmshms.Services.AvailabilityJobs;
using Orapmshms.Services.Logging;

namespace Orapmshms.Services;

/// <summary>
/// MVC port of Reservation.aspx.cs. The UI has been changed to the supplied Check-In HTML,
/// but the business rules remain database-driven and keep the legacy table/status conventions.
/// Program.cs does not need to register this type; CheckInController constructs it from services
/// already registered by the application.
/// </summary>
public sealed class CheckInService : ICheckInService
{
    private readonly string _connectionString;
    private readonly IHotelClock _hotelClock;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IAvailabilityAutoUpdateQueue _availabilityQueue;
    private readonly ILogger<CheckInService> _logger;
    private readonly GuestStayEmailService _stayEmail;

    // Check-In is a very interactive page. Hotel configuration and page permissions do not
    // change on every reservation click, so keep a short in-process cache. The normal page
    // load warms these entries and subsequent AJAX reservation loads avoid the same 6-8
    // configuration/permission round trips. Short TTLs keep administration changes fresh.
    private static readonly ConcurrentDictionary<string, HotelSettingsCacheEntry> HotelSettingsCache =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, PermissionCacheEntry> PermissionCache =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan HotelSettingsCacheTtl = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan PermissionCacheTtl = TimeSpan.FromSeconds(60);

    public CheckInService(
        IConfiguration configuration,
        IHotelClock hotelClock,
        IHttpClientFactory httpClientFactory,
        IAvailabilityAutoUpdateQueue availabilityQueue,
        ILogger<CheckInService> logger)
    {
        _connectionString = configuration.GetConnectionString("con")
            ?? throw new InvalidOperationException("Connection string 'con' is missing.");
        _hotelClock = hotelClock;
        _httpClientFactory = httpClientFactory;
        _availabilityQueue = availabilityQueue;
        _logger = logger;
        _stayEmail = new GuestStayEmailService(_connectionString, logger);
    }

    public async Task<CheckInPageViewModel> GetPageAsync(
        string hotelId,
        string hotelName,
        string userId,
        string userName,
        string? lookup,
        CancellationToken ct = default, bool isCouncil = false)
    {
        EnsureSession(hotelId, userId);
        var now = _hotelClock.GetHotelNow(hotelId);
        var model = new CheckInPageViewModel
        {
            HotelId = hotelId,
            HotelName = hotelName,
            UserId = userId,
            UserName = userName,
            IsCouncil = isCouncil,
            HotelToday = now.Date,
            Guest = new GuestCheckInInput
            {
                ArrivalDate = now.Date,
                DepartureDate = now.Date.AddDays(1),
                ArrivalTime = now.ToString("HH:mm", CultureInfo.InvariantCulture),
                DepartureTime = "12:00"
            }
        };

        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);

        await LoadHotelSettingsAsync(cn, model, ct);
        var permission = await LoadPermissionsAsync(cn, hotelId, userId, ct);
        ApplyPermissions(model, permission);

        model.PaymentMethods = (await LoadSimpleLookupAsync(cn,
            "SELECT method FROM dbo.PaymentMethodTB WHERE hotel_id=@hotel AND LOWER(LTRIM(RTRIM(method))) NOT IN ('credit','bill to company','credit / bill to company','credit/bill to company') ORDER BY orderid", "method", hotelId, ct)).ToList();
        model.Companies = (await LoadSimpleLookupAsync(cn,
            "SELECT company FROM dbo.CompaniesTB WHERE hotel_id=@hotel AND ISNULL(is_active,1)=1 ORDER BY company", "company", hotelId, ct)).ToList();
        model.Sources = (await LoadSimpleLookupAsync(cn,
            "SELECT source FROM dbo.SourceTB WHERE hotel_id=@hotel ORDER BY source", "source", hotelId, ct)).ToList();
        model.Countries = (await LoadCountriesAsync(cn, ct)).ToList();
        model.ChargeDescriptions = (await LoadSimpleLookupAsync(cn,
            "SELECT DISTINCT category FROM dbo.create_room WHERE hotel_id=@hotel ORDER BY category", "category", hotelId, ct)).ToList();
        model.Categories = (await LoadRoomCategoriesAsync(cn, hotelId, ct)).ToList();
        if (isCouncil)
        {
            var allowed = await CouncilRoomAccess.LoadAsync(cn, null, hotelId, userId, ct, categories: true);
            model.Categories = model.Categories.Where(x => allowed.Contains(x.Text)).ToList();
        }
        model.PromoCodes = (await LoadPromoCodesAsync(cn, hotelId, ct)).ToList();
        model.StripeReaders = (await LoadStripeReadersAsync(cn, hotelId, ct)).ToList();

        if (!string.IsNullOrWhiteSpace(lookup))
            await LoadExistingAsync(cn, model, lookup.Trim(), permission, ct);

        if (!string.IsNullOrWhiteSpace(model.Guest.Country))
            model.Cities = (await GetCitiesInternalAsync(cn, model.Guest.Country, ct)).ToList();

        if (model.ReservationId.Length > 0)
        {
            model.Charges = (await LoadChargesAsync(cn, hotelId, model.ReservationId, permission, ct)).ToList();
            ApplyReservationDateModeFromCharges(model);

            // Stay dates remain editable for an active Individual/Single booking whether
            // it is still a reservation or already checked in. Multiple physical rooms are
            // supported for departure Extend/Shrink; the service applies the change to the
            // active room rows in one transaction.
            var activeStay = IsReservation(model.ReservationStatus) || IsCheckIn(model.ReservationStatus);
            model.CanEditDates = activeStay && !model.HasMixedRoomDates;
            model.CanExtendReservation = activeStay && !model.HasMixedRoomDates;

            ApplyCheckedOutReadOnly(model);
            model.PaymentLog = (await LoadPaymentLogAsync(cn, hotelId, model.ReservationId, permission, ct)).ToList();
            model.SecurityLog = (await LoadSecurityLogAsync(cn, hotelId, model.ReservationId, ct)).ToList();
            model.Laundry = (await LoadLaundryAsync(cn, hotelId, model.ReservationId, ct)).ToList();
            model.Discounts = (await LoadDiscountsAsync(cn, hotelId, model.ReservationId, ct)).ToList();
            model.Totals = await LoadTotalsAsync(cn, hotelId, model.ReservationId, model.IsRoundTotal, ct);
            var hasPostedFiscalInvoice = await HasValidFbrInvoiceAsync(cn, hotelId, model.ReservationId, ct);
            model.CanPostAndPrint = model.FbrEnabled && !hasPostedFiscalInvoice;
            if (hasPostedFiscalInvoice) model.CanAddCheckedOutService = false;
            ApplyActionMenu(model);
            await RefreshUndoCheckoutButtonAsync(cn, model, hotelId, userId, hasPostedFiscalInvoice, ct);
        }
        else
        {
            model.ShowCheckInAction = true;
            model.ShowUndoCheckInAction = false;
            model.ShowCheckOutAction = false;
        }

        return model;
    }

    /// <summary>
    /// Lightweight reservation refresh used by the Check-In AJAX UI.  Unlike GetPageAsync,
    /// this intentionally skips static page lookups (countries, companies, sources, categories,
    /// payment methods, readers, etc.) because those controls are already present in the browser.
    /// Only reservation-specific data is reloaded, which makes search selection and post-action
    /// refreshes much faster without changing the underlying business rules.
    /// </summary>
    public async Task<CheckInPageViewModel> GetReservationStateAsync(
        string hotelId,
        string hotelName,
        string userId,
        string userName,
        string lookup,
        CancellationToken ct = default)
    {
        EnsureSession(hotelId, userId);
        if (string.IsNullOrWhiteSpace(lookup))
            throw new ArgumentException("Reservation ID is required.", nameof(lookup));

        var now = _hotelClock.GetHotelNow(hotelId);
        var model = new CheckInPageViewModel
        {
            HotelId = hotelId,
            HotelName = hotelName,
            UserId = userId,
            UserName = userName,
            HotelToday = now.Date,
            Guest = new GuestCheckInInput
            {
                ArrivalDate = now.Date,
                DepartureDate = now.Date.AddDays(1),
                ArrivalTime = now.ToString("HH:mm", CultureInfo.InvariantCulture),
                DepartureTime = "12:00"
            }
        };

        var stateLoadStarted = Environment.TickCount64;
        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);

        // Settings and permissions affect row actions, totals and action buttons, so they remain
        // part of the lightweight refresh.  Static dropdown data is deliberately not reloaded.
        await LoadHotelSettingsAsync(cn, model, ct);
        var permission = await LoadPermissionsAsync(cn, hotelId, userId, ct);
        ApplyPermissions(model, permission);

        await LoadExistingAsync(cn, model, lookup.Trim(), permission, ct);
        var coreLoadMs = Environment.TickCount64 - stateLoadStarted;
        if (string.IsNullOrWhiteSpace(model.ReservationId))
            throw new KeyNotFoundException("Reservation was not found.");

        // These reservation panels are independent read operations. Loading them serially was
        // the main reason a search-result click felt slow: every panel waited for the previous
        // SQL round trip. Run them in parallel on pooled SQL connections, while keeping the
        // same queries/business rules and the same final model.
        var reservationId = model.ReservationId;
        var chargesTask = WithOpenConnectionAsync(c => LoadChargesAsync(c, hotelId, reservationId, permission, ct), ct);
        var paymentTask = WithOpenConnectionAsync(c => LoadPaymentLogAsync(c, hotelId, reservationId, permission, ct), ct);
        var securityTask = WithOpenConnectionAsync(c => LoadSecurityLogAsync(c, hotelId, reservationId, ct), ct);
        var laundryTask = WithOpenConnectionAsync(c => LoadLaundryAsync(c, hotelId, reservationId, ct), ct);
        var discountTask = WithOpenConnectionAsync(c => LoadDiscountsAsync(c, hotelId, reservationId, ct), ct);
        var totalsTask = WithOpenConnectionAsync(c => LoadTotalsAsync(c, hotelId, reservationId, model.IsRoundTotal, ct), ct);
        var fbrTask = model.FbrEnabled
            ? WithOpenConnectionAsync(c => HasValidFbrInvoiceAsync(c, hotelId, reservationId, ct), ct)
            : Task.FromResult(false);

        var panelsStarted = Environment.TickCount64;
        await Task.WhenAll(new Task[] { chargesTask, paymentTask, securityTask, laundryTask, discountTask, totalsTask, fbrTask });
        var panelsLoadMs = Environment.TickCount64 - panelsStarted;

        model.Charges = (await chargesTask).ToList();
        ApplyReservationDateModeFromCharges(model);
        ApplyCheckedOutReadOnly(model);
        model.PaymentLog = (await paymentTask).ToList();
        model.SecurityLog = (await securityTask).ToList();
        model.Laundry = (await laundryTask).ToList();
        model.Discounts = (await discountTask).ToList();
        model.Totals = await totalsTask;
        var hasPostedFiscalInvoice = await fbrTask;
        model.CanPostAndPrint = model.FbrEnabled && !hasPostedFiscalInvoice;
        if (hasPostedFiscalInvoice) model.CanAddCheckedOutService = false;

        var activeStay = IsReservation(model.ReservationStatus) || IsCheckIn(model.ReservationStatus);
        model.CanEditDates = activeStay && !model.HasMixedRoomDates;
        model.CanExtendReservation = activeStay && !model.HasMixedRoomDates;
        ApplyActionMenu(model);
        await RefreshUndoCheckoutButtonAsync(cn, model, hotelId, userId, hasPostedFiscalInvoice, ct);

        _logger.LogInformation(
            "Check-in reservation state {RegId}: core {CoreMs} ms, panels {PanelsMs} ms, total {TotalMs} ms.",
            model.ReservationId, coreLoadMs, panelsLoadMs, Environment.TickCount64 - stateLoadStarted);

        return model;
    }

    /// <summary>
    /// Fast state loader for the shared Room Security popup. It intentionally
    /// avoids the full Check-In page graph and loads only the data the popup needs.
    /// Independent reservation-specific reads run in parallel on pooled SQL
    /// connections so Calendar and Check-In open the popup quickly.
    /// </summary>
    public async Task<CheckInRoomSecurityState> GetRoomSecurityStateAsync(
        string hotelId,
        string userId,
        string regId,
        CancellationToken ct = default)
    {
        EnsureSession(hotelId, userId);
        regId = (regId ?? string.Empty).Trim();
        if (regId.Length == 0)
            throw new ArgumentException("Reservation ID is required.", nameof(regId));

        var settingsModel = new CheckInPageViewModel
        {
            HotelId = hotelId,
            UserId = userId
        };

        await using (var cn = new SqlConnection(_connectionString))
        {
            await cn.OpenAsync(ct);
            await LoadHotelSettingsAsync(cn, settingsModel, ct);
            var permission = await LoadPermissionsAsync(cn, hotelId, userId, ct);
            ApplyPermissions(settingsModel, permission);
        }

        var visitTask = WithOpenConnectionAsync(
            c => LoadRoomSecurityVisitIdAsync(c, hotelId, regId, ct), ct);
        var readersTask = WithOpenConnectionAsync(
            c => LoadStripeReadersAsync(c, hotelId, ct), ct);
        var securityTask = WithOpenConnectionAsync(
            c => LoadSecurityLogAsync(c, hotelId, regId, ct), ct);
        var balanceTask = WithOpenConnectionAsync(
            c => GetRoomSecurityBalanceAsync(c, null, hotelId, regId, ct), ct);

        await Task.WhenAll(visitTask, readersTask, securityTask, balanceTask);

        return new CheckInRoomSecurityState
        {
            RegId = regId,
            VisitId = await visitTask,
            Currency = settingsModel.Currency,
            CurrencyCode = settingsModel.CurrencyCode,
            SecurityBalance = Math.Max(0m, await balanceTask),
            CanCardPayment = settingsModel.CanCardPayment,
            IsStripeConfigured = settingsModel.IsStripeConfigured,
            ShowSimulation = settingsModel.ShowSimulation,
            StripeReaders = (await readersTask).ToList(),
            SecurityLog = (await securityTask).ToList()
        };
    }

    private static async Task<string> LoadRoomSecurityVisitIdAsync(
        SqlConnection cn,
        string hotelId,
        string regId,
        CancellationToken ct)
    {
        const string sql = @"
SELECT TOP (1)
       ISNULL(CONVERT(varchar(100), visit_id), '') AS visit_id
FROM dbo.GuestInformationLogTB WITH (READPAST)
WHERE hotel_id=@hotel AND reg_id=@reg
ORDER BY id DESC;";

        await using var cmd = new SqlCommand(sql, cn) { CommandTimeout = 10 };
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@reg", SqlDbType.VarChar, 100).Value = regId;
        var value = await cmd.ExecuteScalarAsync(ct);
        return value == null || value == DBNull.Value
            ? string.Empty
            : Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim() ?? string.Empty;
    }

    public async Task<IReadOnlyList<CheckInSearchResult>> SearchAsync(string hotelId, string term, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(hotelId) || string.IsNullOrWhiteSpace(term))
            return Array.Empty<CheckInSearchResult>();

        var list = new List<CheckInSearchResult>();
        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);

        var cleanTerm = term.Trim();
        var exactId = int.TryParse(cleanTerm, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedId) ? parsedId : -1;

        // Fast path for reservation number / row ID. Do NOT mix exact predicates with name, phone
        // and email OR predicates in the same statement; SQL Server can otherwise choose a scan.
        // Most front-desk searches use the reservation number, so return immediately when found.
        const string exactSql = @"
SELECT TOP (24) reg_id, RowId, GuestName, LastName, PhoneNo, Email, res_status, ArrivalDate, DepartureDate, SourceTable
FROM
(
    /* Keep reg_id and numeric-ID lookups as separate seekable branches.
       The previous OR predicate could make SQL Server scan a large reservation table. */
    SELECT reg_id, ID AS RowId, GuestName, LastName, PhoneNo, Email, res_status, ArrivalDate, DepartureDate,
           'GuestInformationLogTB' AS SourceTable, 0 AS MatchOrder, 0 AS SourceOrder
    FROM dbo.GuestInformationLogTB
    WHERE hotel_id=@hotel AND reg_id=@exact

    UNION ALL

    SELECT reg_id, ID AS RowId, GuestName, LastName, PhoneNo, Email, res_status, ArrivalDate, dept_date AS DepartureDate,
           'NewReservationsTB' AS SourceTable, 0 AS MatchOrder, 1 AS SourceOrder
    FROM dbo.NewReservationsTB
    WHERE hotel_id=@hotel AND reg_id=@exact

    UNION ALL

    SELECT reg_id, ID AS RowId, GuestName, LastName, PhoneNo, Email, res_status, ArrivalDate, DepartureDate,
           'GuestInformationLogTB' AS SourceTable, 1 AS MatchOrder, 0 AS SourceOrder
    FROM dbo.GuestInformationLogTB
    WHERE @exactId>=0 AND hotel_id=@hotel AND ID=@exactId AND ISNULL(reg_id,'')<>@exact

    UNION ALL

    SELECT reg_id, ID AS RowId, GuestName, LastName, PhoneNo, Email, res_status, ArrivalDate, dept_date AS DepartureDate,
           'NewReservationsTB' AS SourceTable, 1 AS MatchOrder, 1 AS SourceOrder
    FROM dbo.NewReservationsTB
    WHERE @exactId>=0 AND hotel_id=@hotel AND ID=@exactId AND ISNULL(reg_id,'')<>@exact
) x
ORDER BY MatchOrder, SourceOrder, RowId DESC
OPTION (RECOMPILE);";

        await using (var exact = new SqlCommand(exactSql, cn) { CommandTimeout = 5 })
        {
            exact.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId.Trim();
            exact.Parameters.Add("@exact", SqlDbType.VarChar, 180).Value = cleanTerm;
            exact.Parameters.Add("@exactId", SqlDbType.Int).Value = exactId;
            await using var rd = await exact.ExecuteReaderAsync(ct);
            while (await rd.ReadAsync(ct)) list.Add(ReadSearchResult(rd));
        }
        if (list.Count > 0) return list;

        // Prefix search is the normal live-search path and remains index-friendly.
        const string prefixSql = @"
SELECT TOP (24) reg_id, RowId, GuestName, LastName, PhoneNo, Email, res_status, ArrivalDate, DepartureDate, SourceTable
FROM
(
    SELECT reg_id, ID AS RowId, GuestName, LastName, PhoneNo, Email, res_status, ArrivalDate, DepartureDate,
           'GuestInformationLogTB' AS SourceTable, 0 AS SourceOrder
    FROM dbo.GuestInformationLogTB
    WHERE hotel_id=@hotel
      AND (reg_id LIKE @prefix OR GuestName LIKE @prefix OR LastName LIKE @prefix
           OR CONCAT(ISNULL(GuestName,''),' ',ISNULL(LastName,'')) LIKE @prefix
           OR PhoneNo LIKE @prefix OR Email LIKE @prefix)

    UNION ALL

    SELECT reg_id, ID AS RowId, GuestName, LastName, PhoneNo, Email, res_status, ArrivalDate, dept_date AS DepartureDate,
           'NewReservationsTB' AS SourceTable, 1 AS SourceOrder
    FROM dbo.NewReservationsTB
    WHERE hotel_id=@hotel
      AND (reg_id LIKE @prefix OR GuestName LIKE @prefix OR LastName LIKE @prefix
           OR CONCAT(ISNULL(GuestName,''),' ',ISNULL(LastName,'')) LIKE @prefix
           OR PhoneNo LIKE @prefix OR Email LIKE @prefix)
) x
ORDER BY SourceOrder, RowId DESC
OPTION (RECOMPILE);";

        await using (var prefix = new SqlCommand(prefixSql, cn) { CommandTimeout = 6 })
        {
            prefix.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId.Trim();
            prefix.Parameters.Add("@prefix", SqlDbType.VarChar, 200).Value = cleanTerm + "%";
            await using var rd = await prefix.ExecuteReaderAsync(ct);
            while (await rd.ReadAsync(ct)) list.Add(ReadSearchResult(rd));
        }

        // Preserve legacy mid-string search only when prefix search did not provide enough results.
        if (list.Count < 10 && cleanTerm.Length >= 3)
        {
            const string fallbackSql = @"
SELECT TOP (16) reg_id, RowId, GuestName, LastName, PhoneNo, Email, res_status, ArrivalDate, DepartureDate, SourceTable
FROM
(
    SELECT reg_id, ID AS RowId, GuestName, LastName, PhoneNo, Email, res_status, ArrivalDate, DepartureDate,
           'GuestInformationLogTB' AS SourceTable, 0 AS SourceOrder
    FROM dbo.GuestInformationLogTB WHERE hotel_id=@hotel
    UNION ALL
    SELECT reg_id, ID AS RowId, GuestName, LastName, PhoneNo, Email, res_status, ArrivalDate, dept_date AS DepartureDate,
           'NewReservationsTB' AS SourceTable, 1 AS SourceOrder
    FROM dbo.NewReservationsTB WHERE hotel_id=@hotel
) x
WHERE reg_id LIKE @contains OR ISNULL(GuestName,'') LIKE @contains OR ISNULL(LastName,'') LIKE @contains
   OR CONCAT(ISNULL(GuestName,''),' ',ISNULL(LastName,'')) LIKE @contains
   OR ISNULL(PhoneNo,'') LIKE @contains OR ISNULL(Email,'') LIKE @contains
ORDER BY SourceOrder, RowId DESC
OPTION (RECOMPILE);";
            await using var fallback = new SqlCommand(fallbackSql, cn) { CommandTimeout = 6 };
            fallback.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId.Trim();
            fallback.Parameters.Add("@contains", SqlDbType.VarChar, 200).Value = "%" + cleanTerm + "%";
            await using var rd = await fallback.ExecuteReaderAsync(ct);
            var seen = new HashSet<string>(list.Select(x => $"{x.SourceTable}|{x.RowId}|{x.RegId}"), StringComparer.OrdinalIgnoreCase);
            while (list.Count < 24 && await rd.ReadAsync(ct))
            {
                var item = ReadSearchResult(rd);
                if (seen.Add($"{item.SourceTable}|{item.RowId}|{item.RegId}")) list.Add(item);
            }
        }

        return list;
    }

    private static CheckInSearchResult ReadSearchResult(SqlDataReader rd) => new()
    {
        RegId = S(rd, "reg_id"),
        RowId = I(rd, "RowId"),
        GuestName = S(rd, "GuestName"),
        LastName = S(rd, "LastName"),
        Phone = S(rd, "PhoneNo"),
        Email = S(rd, "Email"),
        Status = S(rd, "res_status"),
        Arrival = DateAny(rd, "ArrivalDate"),
        Departure = DateAny(rd, "DepartureDate"),
        SourceTable = S(rd, "SourceTable")
    };

    public Task<IReadOnlyList<CheckInSearchResult>> SearchGuestSuggestionsAsync(string hotelId, string term, CancellationToken ct = default)
        => SearchAsync(hotelId, term, ct);

    public async Task<GuestCheckInInput?> GetGuestByPhoneOrEmailAsync(string hotelId, string value, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        const string sql = @"
SELECT TOP (1) *
FROM dbo.GuestInformation
WHERE hotel_id=@hotel AND (PhoneNo=@value OR Email=@value)
ORDER BY id DESC;";
        await using var cmd = new SqlCommand(sql, cn);
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@value", SqlDbType.VarChar, 180).Value = value.Trim();
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        if (!await rd.ReadAsync(ct)) return null;
        return new GuestCheckInInput
        {
            FirstName = S(rd, "GuestName"), LastName = S(rd, "LastName"), Phone = S(rd, "PhoneNo"),
            Email = S(rd, "Email"), Address = S(rd, "Address"), Country = S(rd, "Country"), City = S(rd, "City"),
            VatNo = S(rd, "CNIC"), PassportNo = S(rd, "VisaPassportNo"), Company = S(rd, "Status"), Source = S(rd, "Agency")
        };
    }

    public async Task<IReadOnlyList<LookupOption>> GetCitiesAsync(string country, CancellationToken ct = default)
    {
        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        return await GetCitiesInternalAsync(cn, country, ct);
    }

    public async Task<IReadOnlyList<LookupOption>> GetChargeTypesAsync(string hotelId, string description, CancellationToken ct = default)
    {
        var list = new List<LookupOption>();
        if (string.IsNullOrWhiteSpace(description)) return list;
        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        const string sql = @"
SELECT description, ISNULL(extra_data,'') AS extra_data, ISNULL(localcategoryid,'') AS localcategoryid
FROM dbo.create_room
WHERE hotel_id=@hotel AND category=@category
ORDER BY description;";
        await using var cmd = new SqlCommand(sql, cn);
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@category", SqlDbType.VarChar, 150).Value = description.Trim();
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct))
        {
            list.Add(new LookupOption
            {
                Value = S(rd, "localcategoryid").Length > 0 ? S(rd, "localcategoryid") : S(rd, "description"),
                Text = S(rd, "description"),
                Meta = S(rd, "extra_data"),
                Meta2 = S(rd, "localcategoryid")
            });
        }
        return list;
    }

    public async Task<IReadOnlyList<LookupOption>> GetRoomsAsync(
        string hotelId,
        string userId,
        string category,
        DateTime arrival,
        DateTime departure,
        string? regId,
        CancellationToken ct = default, bool isCouncil = false)
    {
        var list = new List<LookupOption>();
        category = (category ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(category) || departure.Date <= arrival.Date) return list;

        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        var permissions = await LoadPermissionsAsync(cn, hotelId, userId, ct);
        var allowDirty = permissions.HasAction("AllowDirty");
        var councilRooms = isCouncil ? await CouncilRoomAccess.LoadAsync(cn, null, hotelId, userId, ct) : null;

        // Match the WebForms room-number behaviour, while also accepting either
        // category name or local/category id from the MVC category selector.
        const string sql = @"
;WITH cand AS
(
    SELECT DISTINCT
        LTRIM(RTRIM(ISNULL(r.room_no,''))) AS room_no,
        ISNULL(r.room_status,'') AS room_status,
        ISNULL(CONVERT(varchar(100),r.category_id),'') AS category_id,
        ISNULL(r.room_category,'') AS room_category
    FROM dbo.RoomsTB r
    LEFT JOIN dbo.RoomBlocksTB rb
      ON rb.HotelID = r.Hotel_id
     AND rb.RoomNo = r.room_no
     AND rb.IsActive = 1
     AND CAST(rb.BlockStartDate AS date) < @departure
     AND @arrival < DATEADD(day,1,CAST(ISNULL(rb.BlockEndDate,'9999-12-31') AS date))
    WHERE r.Hotel_id=@hotel
      AND rb.BlockID IS NULL
      AND
      (
          LTRIM(RTRIM(ISNULL(r.room_category,'')))=@category
          OR LTRIM(RTRIM(ISNULL(CONVERT(varchar(100),r.category_id),'')))=@category
          OR EXISTS
          (
              SELECT 1
              FROM dbo.create_room cr
              WHERE CONVERT(varchar(50),cr.hotel_id)=CONVERT(varchar(50),r.Hotel_id)
                AND LTRIM(RTRIM(ISNULL(cr.category,'')))='Room Rent'
                AND LTRIM(RTRIM(ISNULL(cr.description,'')))=LTRIM(RTRIM(ISNULL(r.room_category,'')))
                AND
                (
                    LTRIM(RTRIM(ISNULL(cr.description,'')))=@category
                    OR LTRIM(RTRIM(ISNULL(CONVERT(varchar(100),cr.localcategoryid),'')))=@category
                    OR LTRIM(RTRIM(ISNULL(CONVERT(varchar(100),cr.category_id),'')))=@category
                )
          )
      )
      AND
      (
          @allowDirty=1
          OR @arrival < @hotelToday -- current room cleaning status is not historical occupancy
          OR LOWER(LTRIM(RTRIM(ISNULL(r.room_status,'')))) NOT IN ('dirty','notclean','blocked')
      )
)
SELECT c.room_no,c.room_status,c.category_id
FROM cand c
WHERE c.room_no<>''
  AND NOT EXISTS
  (
      SELECT 1
      FROM dbo.payments p
      WHERE p.hotel_id=@hotel
        AND LTRIM(RTRIM(ISNULL(p.room_no,'')))=c.room_no
        AND LTRIM(RTRIM(ISNULL(p.descr,'')))='Room Rent'
        AND (
            LOWER(LTRIM(RTRIM(ISNULL(p.res_status,'')))) IN ('reservation','provisional','tentative','check in','checked in','checkin')
            OR (@arrival < @hotelToday AND LOWER(LTRIM(RTRIM(ISNULL(p.res_status,'')))) IN ('check out','checkout','checked out'))
        )
        AND COALESCE(
                TRY_CONVERT(date,p.ArrivalDate,110),
                TRY_CONVERT(date,p.ArrivalDate,23),
                TRY_CONVERT(date,p.ArrivalDate,103),
                TRY_CONVERT(date,p.ArrivalDate)
            ) < @departure
        AND @arrival < COALESCE(
                CASE WHEN LOWER(LTRIM(RTRIM(ISNULL(p.res_status,'')))) IN ('check out','checkout','checked out')
                     THEN TRY_CONVERT(date,p.actual_checkout_date) END,
                TRY_CONVERT(date,p.DepartureDate,110),
                TRY_CONVERT(date,p.DepartureDate,23),
                TRY_CONVERT(date,p.DepartureDate,103),
                TRY_CONVERT(date,p.DepartureDate)
            )
  )
ORDER BY TRY_CONVERT(int,c.room_no),c.room_no;";

        await using var cmd = new SqlCommand(sql, cn);
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId.Trim();
        cmd.Parameters.Add("@category", SqlDbType.VarChar, 150).Value = category;
        cmd.Parameters.Add("@allowDirty", SqlDbType.Bit).Value = allowDirty;
        cmd.Parameters.Add("@arrival", SqlDbType.Date).Value = arrival.Date;
        cmd.Parameters.Add("@hotelToday", SqlDbType.Date).Value = _hotelClock.GetHotelToday(hotelId);
        cmd.Parameters.Add("@departure", SqlDbType.Date).Value = departure.Date;

        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct))
        {
            var room = S(rd, "room_no");
            if (room.Length == 0 || (councilRooms != null && !councilRooms.Contains(room))) continue;
            list.Add(new LookupOption
            {
                Value = room,
                Text = room,
                Meta = S(rd, "room_status"),
                Meta2 = S(rd, "category_id")
            });
        }
        return list;
    }

    public async Task<IReadOnlyList<LookupOption>> GetRatePlansAsync(string hotelId, string category, CancellationToken ct = default, string? councilUserId = null)
    {
        var list = new List<LookupOption>();
        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        var sql = @"
SELECT localplanid, planname,
       ISNULL(category_id,'') AS category_id,
       ISNULL(category,'') AS category,
       ISNULL(rate,0) AS rate
FROM dbo.category_plan
WHERE hotel_id=@hotel
  AND (
        @all=1
        OR LTRIM(RTRIM(ISNULL(category,'')))=@category
        OR LTRIM(RTRIM(ISNULL(CONVERT(varchar(100),category_id),'')))=@category
      )
ORDER BY category, planname;";
        if (councilUserId != null)
            sql = sql.Replace("ORDER BY category, planname;", @"AND EXISTS (SELECT 1 FROM dbo.UserRatePlanAccess ura
              WHERE ura.hotel_id=category_plan.hotel_id AND ura.LocalPlanId=category_plan.localplanid
                AND CONVERT(varchar(100),ura.UserId)=@councilUser)
ORDER BY category, planname;");
        await using var cmd = new SqlCommand(sql, cn);
        if (councilUserId != null) cmd.Parameters.Add("@councilUser", SqlDbType.VarChar, 100).Value = councilUserId;
        var cleanCategory = category?.Trim() ?? string.Empty;
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@category", SqlDbType.VarChar, 150).Value = cleanCategory;
        cmd.Parameters.Add("@all", SqlDbType.Bit).Value = cleanCategory == "*" || cleanCategory.Length == 0;
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct))
            list.Add(new LookupOption
            {
                Value = S(rd, "localplanid"),
                Text = S(rd, "planname"),
                Meta = S(rd, "category_id"),
                Meta2 = S(rd, "category"),
                Amount = M(rd, "rate")
            });
        return list;
    }

    public async Task<RateQuoteResult> GetRateQuoteAsync(string hotelId, RateQuoteRequest request, CancellationToken ct = default)
    {
        if (request.DepartureDate <= request.ArrivalDate)
            return new RateQuoteResult();

        if (request.MonthWise)
        {
            var months = CalculateMonthCount(request.ArrivalDate, request.DepartureDate);
            return new RateQuoteResult
            {
                Total = Math.Round(Math.Max(0m, request.MonthlyRate) * months, 2),
                StayCount = months,
                StayUnit = "Months"
            };
        }

        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        var endRateDate = request.DepartureDate.Date.AddDays(-1);
        const string sql = @"
DECLARE @arrival_date DATE=@arrival, @dept_date DATE=@lastNight;
WITH DateRange AS
(
    SELECT @arrival_date AS [date]
    UNION ALL
    SELECT DATEADD(DAY,1,[date]) FROM DateRange WHERE [date] < @dept_date
),
CategoryRate AS
(
    SELECT TOP 1 TRY_CONVERT(decimal(18,2),rate) AS fallback_rate,
                 ISNULL(discount_percentage,'0') AS discount_percentage,
                 TRY_CONVERT(date,NULLIF(discount_startdate,'')) AS discount_startdate,
                 TRY_CONVERT(date,NULLIF(discount_enddate,'')) AS discount_enddate
    FROM dbo.category_plan
    WHERE hotel_id=@hotel AND localplanid=@plan AND (category_id=@category OR category=@category)
)
SELECT dr.[date],
       COALESCE(TRY_CONVERT(decimal(18,2),r1.rate),TRY_CONVERT(decimal(18,2),r2.rate),cr.fallback_rate,0) AS rate,
       CASE WHEN r1.rate IS NOT NULL THEN 'ReservationRates'
            WHEN r2.rate IS NOT NULL THEN 'datesrates'
            WHEN cr.fallback_rate IS NOT NULL THEN 'category_plan' ELSE 'No Rate Found' END AS source,
       ISNULL(TRY_CONVERT(decimal(18,2),cr.discount_percentage),0) AS discount_percentage,
       cr.discount_startdate, cr.discount_enddate
FROM DateRange dr
LEFT JOIN dbo.NewReservationRate r1
  ON r1.rate_date=dr.[date] AND r1.reg_id=@reg AND r1.hotel_id=@hotel
 AND r1.plan_name=@plan AND (r1.category_id=@category OR @category='')
LEFT JOIN dbo.datesrates r2
  ON r2.[date]=dr.[date] AND r2.hotel_id=@hotel AND r2.planid=@plan
 AND (r2.category_id=@category OR @category='')
CROSS JOIN CategoryRate cr
ORDER BY dr.[date]
OPTION (MAXRECURSION 370);";
        await using var cmd = new SqlCommand(sql, cn);
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = request.RegId?.Trim() ?? string.Empty;
        cmd.Parameters.Add("@plan", SqlDbType.VarChar, 100).Value = request.PlanId?.Trim() ?? string.Empty;
        cmd.Parameters.Add("@category", SqlDbType.VarChar, 100).Value = request.CategoryId?.Trim() ?? string.Empty;
        cmd.Parameters.Add("@arrival", SqlDbType.Date).Value = request.ArrivalDate.Date;
        cmd.Parameters.Add("@lastNight", SqlDbType.Date).Value = endRateDate;

        var result = new RateQuoteResult { StayUnit = "Nights" };
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct))
        {
            var date = DateAny(rd, "date") ?? request.ArrivalDate.Date;
            var rate = M(rd, "rate");
            var source = S(rd, "source");
            var discountPct = M(rd, "discount_percentage");
            var start = DateAny(rd, "discount_startdate");
            var end = DateAny(rd, "discount_enddate");
            if (!source.Equals("ReservationRates", StringComparison.OrdinalIgnoreCase)
                && start.HasValue && end.HasValue && date >= start.Value.Date && date <= end.Value.Date && discountPct > 0)
                rate = Math.Round(rate - (rate * discountPct / 100m), 2);
            result.Rates.Add(new DailyRateRow { Date = date, Rate = rate, Source = source });
            result.Total += rate;
        }
        result.StayCount = result.Rates.Count;
        result.Total = Math.Round(result.Total, 2);
        return result;
    }

    public async Task<CheckInOperationResult> SaveGuestAsync(
        string hotelId, string userId, string userName, string ip, SaveGuestRequest request, CancellationToken ct = default)
    {
        EnsureSession(hotelId, userId);
        var g = request?.Guest ?? new GuestCheckInInput();
        var validation = ValidateGuest(g);
        if (validation.Length > 0) return CheckInOperationResult.Fail(validation);
        if (ContainsParentheses(g.Phone)) return CheckInOperationResult.Fail("Phone number cannot contain parentheses.");

        var now = _hotelClock.GetHotelNow(hotelId);
        var regId = (g.RegId ?? string.Empty).Trim();
        var legacyReservationId = (request?.LegacyReservationId ?? string.Empty).Trim();
        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(ct);
        try
        {
            if (regId.Length == 0 && legacyReservationId.Length > 0)
                regId = await ResolveReservationRegIdAsync(cn, tx, hotelId, legacyReservationId, ct);
            if (regId.Length == 0) regId = now.ToString("yyMMddHHmmss", CultureInfo.InvariantCulture);

            if (!await CorporateLedgerSql.ValidSelectionAsync(cn, tx, hotelId, regId, g.Company, ct))
                return CheckInOperationResult.Fail("Select an active company for this hotel.");
            if(await CorporateLedgerSql.TransferredAsync(cn,tx,hotelId,regId,ct)>0)
                return CheckInOperationResult.Fail("This reservation was billed to a company and cannot be checked in again.");
            var visitId = await GetNextVisitIdAsync(cn, tx, hotelId, ct);
            var customNo = await UpsertGuestMasterAsync(cn, tx, hotelId, userId, userName, ip, regId, visitId, g, ct);

            await CopyOrInsertGuestLogAsync(cn, tx, hotelId, userId, userName, ip, regId, visitId, customNo, g, ct);

            await using (var update = new SqlCommand(@"
UPDATE dbo.PaymentsLogTB
SET visit_id=@visit, departure_date=@departure
WHERE hotel_id=@hotel AND reg_id=@reg;
UPDATE dbo.PaymentsUpdateTB
SET visit_id=@visit, departure_date=@departure
WHERE hotel_id=@hotel AND reg_id=@reg;", cn, tx))
            {
                update.Parameters.Add("@visit", SqlDbType.VarChar, 50).Value = visitId;
                update.Parameters.Add("@departure", SqlDbType.VarChar, 50).Value = FmtLegacyDate(g.DepartureDate);
                update.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                update.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
                await update.ExecuteNonQueryAsync(ct);
            }

            await PreserveBookingIdAndDeleteReservationAsync(cn, tx, hotelId, regId, ct);

            await InsertSystemLogAsync(cn, tx, hotelId, userId, userName, ip, "Proceed From Reservation", regId, ct);
            await ReservationAuditWriter.WriteAsync(cn, tx, hotelId, regId, userId, userName, ip,
                "SAVE GUEST / PROCEED FROM RESERVATION",
                $"Guest record saved; registration {regId} proceeded from NewReservationsTB to GuestInformationLogTB.",
                _hotelClock.GetHotelNow(hotelId), ct);
            await tx.CommitAsync(ct);
            return CheckInOperationResult.Ok("Guest details saved. You can now add rooms/services and complete check-in.", regId,
                int.TryParse(visitId, out var v) ? v : null);
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync(ct);
            _logger.LogError(ex, "SaveGuest failed for hotel {HotelId}.", hotelId);
            return CheckInOperationResult.Fail("Unable to save guest details. " + ex.Message);
        }
    }

    public async Task<CheckInOperationResult> UpdateGuestAsync(
        string hotelId, string userId, string userName, string ip, UpdateGuestRequest request, CancellationToken ct = default)
    {
        var g = request?.Guest ?? new GuestCheckInInput();
        if (string.IsNullOrWhiteSpace(g.RegId)) return CheckInOperationResult.Fail("Reservation ID is required.");
        var validation = ValidateGuest(g);
        if (validation.Length > 0) return CheckInOperationResult.Fail(validation);
        if (ContainsParentheses(g.Phone)) return CheckInOperationResult.Fail("Phone number cannot contain parentheses.");

        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        var permissions = await LoadPermissionsAsync(cn, hotelId, userId, ct);
        if (!permissions.HasAction("btnUpdateGuest"))
            return CheckInOperationResult.Fail("You do not have permission to update guest details.");
        var currentStatus = await GetReservationStatusAsync(cn, null, hotelId, g.RegId, ct);
        var editingCheckedOut = IsCheckedOut(currentStatus);
        if (editingCheckedOut)
        {
            // Bypass the short-lived UI permission cache for sensitive post-checkout edits.
            permissions = await LoadPermissionsCoreAsync(cn, hotelId, userId, ct);
            if (!permissions.HasExplicitAction("btnUpdateGuest") || !permissions.HasExplicitAction("Edit Details After Checkout"))
                return CheckInOperationResult.Fail("Edit Details After Checkout and Update Guest Info permissions are required after checkout.");
        }

        var existingType = await GetReservationTypeForGuestUpdateAsync(cn, hotelId, g.RegId, ct);
        var datedRoomRows = await GetRoomRowsAsync(cn, null, hotelId, g.RegId, ct);
        var hasMixedRoomDates = HasMixedDatesAcrossRooms(datedRoomRows);
        var currentStay = await GetCurrentStayAsync(cn, hotelId, g.RegId, ct, editingCheckedOut);
        if (!currentStay.Arrival.HasValue || !currentStay.Departure.HasValue)
            return CheckInOperationResult.Fail("Current reservation dates could not be determined.");

        // For multi-room reservations with different room stays, the hidden
        // master fields are not an authoritative date-editing surface.
        if (hasMixedRoomDates &&
            (g.ArrivalDate.Date != currentStay.Arrival.Value.Date ||
             g.DepartureDate.Date != currentStay.Departure.Value.Date))
            return CheckInOperationResult.Fail("This reservation has rooms with different stay dates. Dates must be managed per room; guest details can still be updated.");

        // After checkout arrival is locked, departure alone may be corrected.
        // Historical charges, room rows, tax totals and the fiscal invoice are NOT recalculated.
        if (editingCheckedOut)
        {
            if (!IsSingleReservationType(existingType))
            {
                // Preserve the existing ability to edit checked-out group guest
                // details; only the master dates remain immutable for groups.
                g.ArrivalDate = currentStay.Arrival.Value.Date;
                g.DepartureDate = currentStay.Departure.Value.Date;
            }
            else
            {
                if (g.ArrivalDate.Date != currentStay.Arrival.Value.Date)
                    return CheckInOperationResult.Fail("Arrival date is locked after checkout. Reload and change only departure.");
                if (g.DepartureDate.Date <= currentStay.Arrival.Value.Date)
                    return CheckInOperationResult.Fail("Departure date must be after the original arrival date.");
            }
        }

        var requestedArrival = g.ArrivalDate.Date;
        var requestedDeparture = g.DepartureDate.Date;
        var isSingleReservation = IsSingleReservationType(existingType);
        var requestedDatesDiffer =
            currentStay.Arrival.Value.Date != requestedArrival ||
            currentStay.Departure.Value.Date != requestedDeparture;
        var dateChangeIgnored = false;
        DateChangeOutcome dateOutcome = new();

        var arrivalChanged = currentStay.Arrival.Value.Date != requestedArrival;

        if (!isSingleReservation && requestedDatesDiffer && arrivalChanged)
        {
            // Multi-room/group stays may Extend/Shrink the common departure date here,
            // but moving the arrival edge still belongs to room-level date management.
            dateChangeIgnored = true;
            g.ArrivalDate = currentStay.Arrival.Value.Date;
            g.DepartureDate = currentStay.Departure.Value.Date;
        }

        // Same isolation level as the WebForms UpdateGuestInfo transaction.
        // ReadCommitted avoids unnecessary range locks while the row-level date helpers
        // still perform their own availability validation.
        await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        try
        {
            // A concurrent checkout must not turn an active date/rate update into an
            // unprotected post-checkout change (or vice versa).
            var statusInTransaction = await GetReservationStatusAsync(cn, tx, hotelId, g.RegId, ct);
            if (IsCheckedOut(statusInTransaction) != editingCheckedOut)
            {
                await tx.RollbackAsync(ct);
                return CheckInOperationResult.Fail("The reservation checkout status changed. Reload and try again.");
            }
            if (!await CorporateLedgerSql.ValidSelectionAsync(cn, tx, hotelId, g.RegId, g.Company, ct))
                return CheckInOperationResult.Fail("Select an active company for this hotel.");
            if (await CorporateLedgerSql.TransferredAsync(cn, tx, hotelId, g.RegId, ct)>0 &&
                !string.Equals(await CorporateLedgerSql.SavedCompanyAsync(cn,tx,hotelId,g.RegId,ct),g.Company?.Trim()??"",StringComparison.OrdinalIgnoreCase))
                return CheckInOperationResult.Fail("The invoiced company cannot be changed after credit checkout.");
            await ReservationChangeAudit.CaptureBeforeAsync(cn, tx, hotelId, g.RegId, ct);
            var dateTaxChoice = new DateChangeTaxChoice();
            if (editingCheckedOut && requestedDatesDiffer)
            {
                // Historical date CORRECTION only. Adjust the applicable Room Rent
                // stay dates (below), not amounts or fiscal/payment ledger entries.
                // Row-level lock plus old date comparison protect against competing edits.
                await using var correction = new SqlCommand(@"
UPDATE dbo.GuestInformationLogTB WITH (UPDLOCK)
SET DepartureDate=@newDeparture, totalnights=@correctedNights
WHERE hotel_id=@hotel AND reg_id=@reg
  AND LOWER(REPLACE(LTRIM(RTRIM(ISNULL(res_status,''))),' ','')) IN ('checkout','checkedout')
  AND COALESCE(TRY_CONVERT(date,DepartureDate,110),TRY_CONVERT(date,DepartureDate,23),
               TRY_CONVERT(date,DepartureDate,101),TRY_CONVERT(date,DepartureDate,103),
               TRY_CONVERT(date,DepartureDate))=@oldDeparture;

UPDATE dbo.NewReservationsTB
SET dept_date=@newDeparture, totalnights=@correctedNights
WHERE hotel_id=@hotel AND reg_id=@reg
  AND LOWER(REPLACE(LTRIM(RTRIM(ISNULL(res_status,''))),' ','')) IN ('checkout','checkedout');", cn, tx);
                correction.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                correction.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = g.RegId;
                correction.Parameters.Add("@newDeparture", SqlDbType.VarChar, 50).Value = FmtLegacyDate(requestedDeparture);
                correction.Parameters.Add("@oldDeparture", SqlDbType.Date).Value = currentStay.Departure.Value.Date;
                correction.Parameters.Add("@correctedNights", SqlDbType.Int).Value = (requestedDeparture - currentStay.Arrival.Value.Date).Days;
                // A separate check on the primary guest record guards against a
                // zero-row update, which would otherwise silently report success.
                await using (var ensure = new SqlCommand(@"
SELECT COUNT(1) FROM dbo.GuestInformationLogTB WITH (UPDLOCK, HOLDLOCK)
WHERE hotel_id=@hotel AND reg_id=@reg
  AND LOWER(REPLACE(LTRIM(RTRIM(ISNULL(res_status,''))),' ','')) IN ('checkout','checkedout')
  AND COALESCE(TRY_CONVERT(date,DepartureDate,110),TRY_CONVERT(date,DepartureDate,23),
               TRY_CONVERT(date,DepartureDate,101),TRY_CONVERT(date,DepartureDate,103),
               TRY_CONVERT(date,DepartureDate))=@oldDeparture;", cn, tx))
                {
                    ensure.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                    ensure.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = g.RegId;
                    ensure.Parameters.Add("@oldDeparture", SqlDbType.Date).Value = currentStay.Departure.Value.Date;
                    if (Convert.ToInt32(await ensure.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) == 0)
                    {
                        await tx.RollbackAsync(ct);
                        return CheckInOperationResult.Fail("Checked-out guest dates changed or were not found. Reload and retry.");
                    }
                }
                await correction.ExecuteNonQueryAsync(ct);

                // Keep room-rent dates in dbo.payments aligned with a historical
                // departure correction. Only rows whose OLD departure equals the
                // guest's original departure are touched (e.g. last segment of
                // an extended stay). Never alter payment logs, amounts, tax,
                // discounts, rates, or previously issued fiscal invoices.
                var endingRoomRows = datedRoomRows
                    .Where(x => x.DepartureDate?.Date == currentStay.Departure.Value.Date)
                    .ToList();
                // Legacy reservations can have a header departure different from the
                // terminal Room Rent segment. If exactly one physical room exists,
                // correct the segment with the latest departure instead; never
                // modify unrelated service rows or earlier room segments.
                if (datedRoomRows.Count > 0 && endingRoomRows.Count == 0)
                {
                    var physicalRooms = datedRoomRows.Select(x => (x.RoomNo ?? "").Trim())
                        .Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    if (physicalRooms.Count != 1 || datedRoomRows.Any(x => !x.DepartureDate.HasValue))
                        throw new InvalidOperationException("Room Rent dates are inconsistent. Reconcile this multi-room or undated reservation before changing departure.");
                    var last = datedRoomRows.Max(x => x.DepartureDate!.Value.Date);
                    endingRoomRows = datedRoomRows.Where(x => x.DepartureDate?.Date == last).ToList();
                }
                if (endingRoomRows.Any(x => x.ArrivalDate.HasValue && x.ArrivalDate.Value.Date >= requestedDeparture))
                    throw new InvalidOperationException("The corrected departure cannot be on or before an affected room segment's arrival date.");

                if (endingRoomRows.Count > 0)
                {
                    await using var updatePaymentDates = new SqlCommand(@"
UPDATE dbo.payments
SET DepartureDate = @newDeparture,
    Nights = DATEDIFF(day,
        COALESCE(TRY_CONVERT(date, ArrivalDate, 110), TRY_CONVERT(date, ArrivalDate, 23),
                 TRY_CONVERT(date, ArrivalDate, 101), TRY_CONVERT(date, ArrivalDate, 103),
                 TRY_CONVERT(date, ArrivalDate), @originalArrival),
        @newDepartureDate)
WHERE hotel_id=@hotel AND reg_id=@reg
  AND LTRIM(RTRIM(ISNULL(descr,''))) = 'Room Rent'
  AND ID IN (" + string.Join(",", endingRoomRows.Select(x => x.Id.ToString(CultureInfo.InvariantCulture))) + @")
  AND COALESCE(TRY_CONVERT(date,DepartureDate,110),TRY_CONVERT(date,DepartureDate,23),
               TRY_CONVERT(date,DepartureDate,101),TRY_CONVERT(date,DepartureDate,103),
               TRY_CONVERT(date,DepartureDate))=@segmentDeparture;", cn, tx);
                    updatePaymentDates.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                    updatePaymentDates.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = g.RegId;
                    updatePaymentDates.Parameters.Add("@oldDeparture", SqlDbType.Date).Value = currentStay.Departure.Value.Date;
                    updatePaymentDates.Parameters.Add("@segmentDeparture", SqlDbType.Date).Value = endingRoomRows[0].DepartureDate!.Value.Date;
                    updatePaymentDates.Parameters.Add("@newDeparture", SqlDbType.VarChar, 50).Value = FmtLegacyDate(requestedDeparture);
                    updatePaymentDates.Parameters.Add("@newDepartureDate", SqlDbType.Date).Value = requestedDeparture;
                    updatePaymentDates.Parameters.Add("@originalArrival", SqlDbType.Date).Value = currentStay.Arrival.Value.Date;
                    var affected = await updatePaymentDates.ExecuteNonQueryAsync(ct);
                    if (affected != endingRoomRows.Count)
                        throw new InvalidOperationException("Room Rent dates were changed concurrently. No correction was saved; reload and retry.");
                }
            }
            else if (requestedDatesDiffer && !dateChangeIgnored)
            {
                var propertyTax = await LoadTaxSettingsAsync(cn, hotelId, ct, tx);
                dateTaxChoice = new DateChangeTaxChoice
                {
                    SelectionConfirmed = request.DateTaxSelectionConfirmed,
                    ApplyGst = request.ApplyGstToDateChange &&
                               propertyTax.GstPercent > 0m &&
                               permissions.HasAny("gsttaxblock", "GST", "VAT", "gst"),
                    ApplyBedTax = request.ApplyBedTaxToDateChange &&
                                  propertyTax.BedTaxPercent > 0m &&
                                  !propertyTax.Label.Equals("VAT", StringComparison.OrdinalIgnoreCase) &&
                                  permissions.HasAny("bedtaxblock", "BedTax", "bedtax"),
                    GstPercent = propertyTax.GstPercent,
                    BedTaxPercent = propertyTax.BedTaxPercent
                };

                dateOutcome = await ApplySingleReservationDateAndRateChangeAsync(
                    cn, tx, hotelId, g.RegId,
                    currentStay.Arrival.Value.Date,
                    currentStay.Departure.Value.Date,
                    requestedArrival,
                    requestedDeparture,
                    dateTaxChoice,
                    ct);

                g.ArrivalDate = requestedArrival;
                g.DepartureDate = requestedDeparture;
            }

            // Save guest/contact details in both reservation sources. A checked-in
            // booking normally lives in GuestInformationLogTB, whereas a pending
            // reservation may exist only in NewReservationsTB. Keep the VAT / NTN
            // field in sync as well; older code omitted it for NewReservationsTB.
            // Each command returns its own row count, so a missing registration
            // cannot be reported as a successful update.
            const string updateGuestLog = @"
SET NOCOUNT ON;
UPDATE dbo.GuestInformationLogTB
SET ArrivalTime=CASE WHEN @preserveCheckedOutStay=1 OR LOWER(LTRIM(RTRIM(ISNULL(res_status,'')))) IN ('check out','checkout','checked out') THEN ArrivalTime ELSE @arrivalTime END,
    DepartureTime=CASE WHEN @preserveCheckedOutStay=1 OR LOWER(LTRIM(RTRIM(ISNULL(res_status,'')))) IN ('check out','checkout','checked out') THEN DepartureTime ELSE @departureTime END,
    GuestName=@first,
    LastName=@last,
    Address=@address,
    Country=@country,
    City=@city,
    NumberOfAdults=CASE WHEN @preserveCheckedOutStay=1 OR LOWER(LTRIM(RTRIM(ISNULL(res_status,'')))) IN ('check out','checkout','checked out') THEN NumberOfAdults ELSE @adults END,
    NumberOfMinors=CASE WHEN @preserveCheckedOutStay=1 OR LOWER(LTRIM(RTRIM(ISNULL(res_status,'')))) IN ('check out','checkout','checked out') THEN NumberOfMinors ELSE @minors END,
    CNIC=@cnic,
    vatno=@vatno,
    VisaPassportNo=@passport,
    Email=@email,
    PhoneNo=@phone,
    Agency=@source,
    Status=@company,
    notes=@notes
WHERE hotel_id=@hotel AND reg_id=@reg;
SELECT @@ROWCOUNT;";

            const string updateNewReservation = @"
SET NOCOUNT ON;
UPDATE dbo.NewReservationsTB
SET GuestName=@first,
    LastName=@last,
    Address=@address,
    Country=@country,
    City=@city,
    number_of_adult=CASE WHEN @preserveCheckedOutStay=1 OR LOWER(LTRIM(RTRIM(ISNULL(res_status,'')))) IN ('check out','checkout','checked out') THEN number_of_adult ELSE @adults END,
    number_of_minor=CASE WHEN @preserveCheckedOutStay=1 OR LOWER(LTRIM(RTRIM(ISNULL(res_status,'')))) IN ('check out','checkout','checked out') THEN number_of_minor ELSE @minors END,
    cnic=@cnic,
    vatno=@vatno,
    visa=@passport,
    Email=@email,
    PhoneNo=@phone,
    Agency=@source,
    Status=@company,
    notes=@notes
WHERE hotel_id=@hotel AND reg_id=@reg;
SELECT @@ROWCOUNT;";

            var guestLogRows = 0;
            var reservationRows = 0;
            await using (var cmd = new SqlCommand(updateGuestLog, cn, tx))
            {
                AddGuestParameters(cmd, hotelId, g);
                cmd.Parameters.Add("@preserveCheckedOutStay", SqlDbType.Bit).Value = editingCheckedOut;
                guestLogRows = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
            }
            await using (var cmd = new SqlCommand(updateNewReservation, cn, tx))
            {
                AddGuestParameters(cmd, hotelId, g);
                cmd.Parameters.Add("@preserveCheckedOutStay", SqlDbType.Bit).Value = editingCheckedOut;
                reservationRows = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
            }
            if (guestLogRows == 0 && reservationRows == 0)
            {
                await tx.RollbackAsync(ct);
                return CheckInOperationResult.Fail("Reservation was not found in the guest or reservation records. Reload and try again.");
            }

            // Existing guests may also have a profile in GuestInformation.
            // Update only profile rows belonging to this registration; do not
            // modify other stays belonging to a repeat guest.
            await using (var cmd = new SqlCommand(@"
UPDATE dbo.GuestInformation
SET GuestName=@first,
    LastName=@last,
    Address=@address,
    Country=@country,
    City=@city,
    CNIC=CASE WHEN NULLIF(@cnic,'') IS NULL THEN @vatno ELSE @cnic END,
    VisaPassportNo=@passport,
    Email=@email,
    PhoneNo=@phone,
    Agency=@source,
    Status=@company
WHERE hotel_id=@hotel AND reg_id=@reg;", cn, tx))
            {
                AddGuestParameters(cmd, hotelId, g);
                await cmd.ExecuteNonQueryAsync(ct);
            }

            if (!editingCheckedOut && requestedDatesDiffer && !dateChangeIgnored)
                await UpdatePaymentTotalsAsync(cn, tx, hotelId, g.RegId, ct);

            // ONE audit event for this Save action, including stay-date changes.
            // Field-level OLD -> NEW values are appended by the shared audit writer.
            var dateAudit = requestedDatesDiffer && !dateChangeIgnored
                ? $" | Stay: {currentStay.Arrival:yyyy-MM-dd} - {currentStay.Departure:yyyy-MM-dd} -> {requestedArrival:yyyy-MM-dd} - {requestedDeparture:yyyy-MM-dd}"
                : string.Empty;
            await InsertReservationActionLogAsync(
                cn, tx, hotelId, userId, userName, ip, g.RegId,
                editingCheckedOut ? (requestedDatesDiffer ? "CORRECT CHECKED-OUT DEPARTURE" : "UPDATE CHECKED-OUT GUEST") : "UPDATE GUEST",
                editingCheckedOut
                    ? (requestedDatesDiffer
                        ? $"Authorized post-checkout departure correction: {currentStay.Departure:yyyy-MM-dd} -> {requestedDeparture:yyyy-MM-dd}. Room Rent dates and nights updated; arrival, charged amounts, taxes, fiscal invoice and checkout status preserved."
                        : "Guest/contact information updated after checkout; stay dates, times, room charges and checkout status preserved.")
                    : "Guest/stay details saved" + dateAudit, ct);

            await tx.CommitAsync(ct);

            if (!editingCheckedOut && requestedDatesDiffer && !dateChangeIgnored)
            {
                var availabilityStart = currentStay.Arrival.Value.Date < requestedArrival
                    ? currentStay.Arrival.Value.Date
                    : requestedArrival;
                var availabilityEnd = currentStay.Departure.Value.Date > requestedDeparture
                    ? currentStay.Departure.Value.Date
                    : requestedDeparture;
                QueueAvailability(
                    hotelId, string.Empty, userId, userName, ip,
                    availabilityStart, availabilityEnd,
                    dateOutcome.CategoryId ?? string.Empty);
            }

            var updateMessage = editingCheckedOut
                ? (requestedDatesDiffer
                    ? "Departure date corrected after checkout. Room Rent payment-row dates and nights updated; amounts, ledger payments and fiscal invoice unchanged."
                    : "Checked-out guest information updated successfully. Arrival, charges and checkout details were preserved.")
                : dateChangeIgnored
                ? "Guest information updated. Stay dates were kept unchanged because this booking uses multiple room/category dates or group room dates."
                : requestedDatesDiffer && !dateChangeIgnored
                    ? "Guest information and stay dates updated successfully."
                    : "Guest details updated successfully.";

            return CheckInOperationResult.Ok(updateMessage, g.RegId, data: new
            {
                datesChanged = requestedDatesDiffer && !dateChangeIgnored,
                dateChangeIgnored,
                arrival = g.ArrivalDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                departure = g.DepartureDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                nights = Math.Max(0, (g.DepartureDate.Date - g.ArrivalDate.Date).Days)
            });
        }
        catch (Exception ex)
        {
            try { await tx.RollbackAsync(ct); } catch { }
            _logger.LogError(ex, "UpdateGuest failed for {RegId}.", g.RegId);
            return CheckInOperationResult.Fail("Unable to update guest. " + ex.Message);
        }
    }

    public async Task<CheckInOperationResult> UpdateGuestNameAsync(
        string hotelId, string userId, string userName, string ip,
        UpdateGuestNameRequest request, CancellationToken ct = default)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.RegId))
            return CheckInOperationResult.Fail("Reservation ID is required.");

        var first = (request.FirstName ?? string.Empty).Trim();
        var last = (request.LastName ?? string.Empty).Trim();
        if (first.Length == 0)
            return CheckInOperationResult.Fail("Guest first name is required.");

        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        var permissions = await LoadPermissionsAsync(cn, hotelId, userId, ct);
        if (!permissions.HasAction("btnUpdateGuest"))
            return CheckInOperationResult.Fail("You do not have permission to update guest details.");
        var currentStatus = await GetReservationStatusAsync(cn, null, hotelId, request.RegId, ct);
        var editingCheckedOut = IsCheckedOut(currentStatus);
        if (editingCheckedOut)
        {
            permissions = await LoadPermissionsCoreAsync(cn, hotelId, userId, ct);
            if (!permissions.HasExplicitAction("btnUpdateGuest") || !permissions.HasExplicitAction("Edit Details After Checkout"))
                return CheckInOperationResult.Fail("Edit Details After Checkout and Update Guest Info permissions are required after checkout.");
        }

        await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(ct);
        try
        {
            var statusInTransaction = await GetReservationStatusAsync(cn, tx, hotelId, request.RegId, ct);
            if (IsCheckedOut(statusInTransaction) != editingCheckedOut)
            {
                await tx.RollbackAsync(ct);
                return CheckInOperationResult.Fail("The reservation checkout status changed. Reload and try again.");
            }
            await ReservationChangeAudit.CaptureBeforeAsync(cn, tx, hotelId, request.RegId, ct);
            await using var cmd = new SqlCommand(@"
UPDATE dbo.GuestInformationLogTB
SET GuestName=@first, LastName=@last
WHERE hotel_id=@hotel AND reg_id=@reg;

UPDATE dbo.NewReservationsTB
SET GuestName=@first, LastName=@last
WHERE hotel_id=@hotel AND reg_id=@reg;", cn, tx);
            cmd.Parameters.Add("@first", SqlDbType.VarChar, 100).Value = first;
            cmd.Parameters.Add("@last", SqlDbType.VarChar, 100).Value = Db(last);
            cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = request.RegId.Trim();
            var affected = await cmd.ExecuteNonQueryAsync(ct);
            if (affected <= 0)
            {
                await tx.RollbackAsync(ct);
                return CheckInOperationResult.Fail("Guest record was not found.");
            }
            await InsertReservationActionLogAsync(cn, tx, hotelId, userId, userName, ip,
                request.RegId,
                editingCheckedOut ? "UPDATE CHECKED-OUT GUEST NAME" : "UPDATE GUEST NAME",
                "Guest first/last name edited.", ct);
            await tx.CommitAsync(ct);
            return CheckInOperationResult.Ok("Guest name updated.", request.RegId.Trim(),
                data: new { firstName = first, lastName = last });
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync(ct);
            _logger.LogError(ex, "Quick guest-name update failed for {RegId}.", request.RegId);
            return CheckInOperationResult.Fail("Unable to update guest name. " + ex.Message);
        }
    }

    public async Task<CheckInOperationResult> AddChargeAsync(
        string hotelId, string hotelName, string userId, string userName, string ip,
        AddCheckInChargeRequest request, CancellationToken ct = default, bool isCouncil = false)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.RegId))
            return CheckInOperationResult.Fail("Save or load the guest before adding a room/service.");
        if (string.IsNullOrWhiteSpace(request.Description))
            return CheckInOperationResult.Fail("Description is required.");

        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        var reservationStatus = await GetReservationStatusAsync(cn, null, hotelId, request.RegId, ct);
        var wasCheckedOut = IsCheckedOut(reservationStatus);
        var permissions = await LoadPermissionsAsync(cn, hotelId, userId, ct);
        if (wasCheckedOut)
        {
            if (!permissions.HasExplicitAction("Edit Details After Checkout") || !permissions.HasExplicitAction("btnUpdateGuest"))
                return CheckInOperationResult.Fail("Edit Details After Checkout and Update Guest Info permissions are required for post-checkout adjustments.");
            if (!request.Description.Trim().Equals("Extras", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(request.Category?.Trim(), "Others", StringComparison.OrdinalIgnoreCase))
                return CheckInOperationResult.Fail("After checkout, only standard Services / Charges adjustments are allowed. Room stays and security movements cannot be added.");
            // Financial adjustments must never silently amend an already-issued fiscal invoice.
            // The same check is repeated inside the transaction before inserting any charge.
        }
        var hotelSettings = await GetHotelSettingsSnapshotAsync(cn, hotelId, ct);

        if (!permissions.HasAny("GST", "VAT", "gst", "gsttaxblock")) request.ApplyGst = false;
        if (!permissions.HasAny("BedTax", "bedtax", "bedtaxblock")) request.ApplyBedTax = false;
        if (!permissions.HasAny("Discount", "discount", "divdiscount")) request.Discount = 0;

        // Tax/month-wise/round-total settings are already cached for this highly interactive page.
        // Reuse the same snapshot instead of querying taxes + HotelsSignUpTB on every Add click.
        var settings = new TaxSettings
        {
            GstPercent = hotelSettings.GstPercent,
            BedTaxPercent = hotelSettings.BedTaxPercent,
            BankTransferTaxPercent = hotelSettings.BankTransferTaxPercent,
            IncludeInRate = hotelSettings.TaxIncludedInRate,
            Label = hotelSettings.TaxLabel
        };
        var isRoomRent = request.Description.Equals("Room Rent", StringComparison.OrdinalIgnoreCase);
        var monthWise = hotelSettings.IsMonthWise;
        var arrival = request.ArrivalDate.Date;
        var departure = request.DepartureDate.Date;
        if (departure <= arrival) return CheckInOperationResult.Fail("Departure date must be after arrival date.");

        RoomOccupancyLimits? occupancyLimits = null;
        if (isRoomRent)
        {
            if (string.IsNullOrWhiteSpace(request.Category)) return CheckInOperationResult.Fail("Room category is required.");
            if (string.IsNullOrWhiteSpace(request.RoomNo)) return CheckInOperationResult.Fail("Room number is required.");
            if (!monthWise && string.IsNullOrWhiteSpace(request.RatePlanId)) return CheckInOperationResult.Fail("Rate plan is required.");
            if (request.RoomAdults < 0 || request.RoomChildren < 0 || request.RoomInfants < 0)
                return CheckInOperationResult.Fail("Room occupancy cannot be negative.");

            occupancyLimits = await GetRoomOccupancyLimitsAsync(
                cn, null, hotelId, request.CategoryId, request.Category, ct);
            if (occupancyLimits == null)
                return CheckInOperationResult.Fail("Room occupancy settings are not configured for this room category.");

            if (request.RoomAdults > occupancyLimits.Adults ||
                request.RoomChildren > occupancyLimits.Children ||
                request.RoomInfants > occupancyLimits.Infants)
            {
                return CheckInOperationResult.Fail(
                    $"Room capacity exceeded. Maximum per room: Adults {occupancyLimits.Adults}, Children {occupancyLimits.Children}, Infants {occupancyLimits.Infants}.");
            }

            if (!await IsRoomAvailableAsync(cn, null, hotelId, request.Category, request.RoomNo, arrival, departure, request.RegId, ct))
                return CheckInOperationResult.Fail("The selected room is no longer available for these dates.");
        }

        var charge = request.Rate;
        var stayCount = monthWise && isRoomRent
            ? CalculateMonthCount(arrival, departure)
            : Math.Max(1, (departure - arrival).Days);
        if (monthWise && isRoomRent && request.MonthlyRate > 0)
            charge = Math.Max(0m, request.MonthlyRate) * stayCount;
        else if (isRoomRent && request.Rate > 0 && request.NumberOfRooms > 0 && request.Rate < 999999999m)
        {
            // getprice returns the full stay amount. When client passes a quoted total, preserve it.
            charge = request.Rate;
        }

        var description = request.Description.Trim();
        var type = request.Category?.Trim() ?? string.Empty;
        var oneNightType = description.Equals("Early Check in", StringComparison.OrdinalIgnoreCase)
            || description.Equals("Late Check in", StringComparison.OrdinalIgnoreCase)
            || description.Equals("Late Check out", StringComparison.OrdinalIgnoreCase)
            || type.Equals("Alaa cart", StringComparison.OrdinalIgnoreCase)
            || type.Equals("Laundry", StringComparison.OrdinalIgnoreCase)
            || type.Equals("Security Deduction", StringComparison.OrdinalIgnoreCase)
            || type.Equals("Airport Shuttle Service", StringComparison.OrdinalIgnoreCase)
            || type.Equals("Refund", StringComparison.OrdinalIgnoreCase)
            || type.Equals("Discount Offers", StringComparison.OrdinalIgnoreCase)
            || type.Equals("Others", StringComparison.OrdinalIgnoreCase);
        if (oneNightType) stayCount = 1;

        if (type.Equals("Discount Offers", StringComparison.OrdinalIgnoreCase) && charge > 0)
            charge = -charge;

        // Tax must be assessed on the discounted charge, not the original rate.
        var discount = Math.Clamp(request.Discount, 0m, Math.Max(0m, charge));
        // Retain negative correction/Discount Offer lines as negative amounts;
        // only positive taxable charges are discounted before tax.
        var taxableRate = charge > 0m ? Math.Max(0m, charge - discount) : charge;
        var gst = request.ApplyGst && taxableRate > 0m ? Math.Round(taxableRate * settings.GstPercent / 100m, 2, MidpointRounding.AwayFromZero) : 0m;
        var bed = request.ApplyBedTax && taxableRate > 0m ? Math.Round(taxableRate * settings.BedTaxPercent / 100m, 2, MidpointRounding.AwayFromZero) : 0m;
        var total = Math.Round(taxableRate + gst + bed, 2, MidpointRounding.AwayFromZero);
        // Exact WebForms storage contract: txt_rate is the full base amount for this
        // payment segment and both payments.Rate and payments.Charge store that amount.
        // The MVC grid derives Rate / Night for display by dividing by Nights.
        var storedRate = charge;

        await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(ct);
        var operationStage = "capturing reservation history";
        try
        {
            if(await CorporateLedgerSql.TransferredAsync(cn,tx,hotelId,request.RegId,ct)>0)
                return CheckInOperationResult.Fail("Reconcile the company invoice before changing this folio.");
            await ReservationChangeAudit.CaptureBeforeAsync(cn, tx, hotelId, request.RegId, ct);
            if (isCouncil && isRoomRent)
            {
                var allowedRooms = await CouncilRoomAccess.LoadAsync(cn, tx, hotelId, userId, ct, category: request.Category);
                if (!allowedRooms.Contains(request.RoomNo.Trim()))
                    return CheckInOperationResult.Fail("The selected room is not assigned to your council account.");
                if (!monthWise && !await CouncilRoomAccess.HasRatePlanAsync(cn, tx, hotelId, userId, request.Category, request.RatePlanId, ct))
                    return CheckInOperationResult.Fail("You do not have access to the selected rate plan.");
            }
            var lockedStatus = await GetReservationStatusAsync(cn, tx, hotelId, request.RegId, ct);
            if (IsCheckedOut(lockedStatus) != wasCheckedOut)
                return CheckInOperationResult.Fail("Reservation status changed. Refresh the reservation and try again.");
            if (wasCheckedOut && await HasIssuedFiscalInvoiceForChargeAsync(cn, tx, hotelId, request.RegId, ct))
                return CheckInOperationResult.Fail("A fiscal invoice has already been issued. Reconcile or correct the invoice before changing charges.");
            if (type.Equals("Security Deduction", StringComparison.OrdinalIgnoreCase))
            {
                var availableSecurity = await GetRoomSecurityBalanceAsync(cn, tx, hotelId, request.RegId, ct);
                if (charge <= 0 || charge > availableSecurity)
                    return CheckInOperationResult.Fail("Security deduction cannot exceed the refundable room security balance.");
                await InsertSecurityMovementInternalAsync(cn, tx, hotelId, userId, userName, ip, new SecurityMovementRequest
                {
                    RegId = request.RegId, VisitId = request.VisitId, Amount = charge,
                    Note = request.DeductionInfo, Method = "Security Deduction", Movement = "deduct"
                }, ct);
            }

            var currentStatus = await GetReservationStatusAsync(cn, tx, hotelId, request.RegId, ct);
            if (currentStatus.Length == 0) currentStatus = "reservation";

            // If staff add a room after the guest is already checked in, keep that room
            // pending until it is explicitly selected and checked in. Services/charges
            // continue to follow the booking's current status.
            var rowStatus = isRoomRent && IsCheckIn(currentStatus)
                ? "reservation"
                : currentStatus;

            const string sql = @"
INSERT INTO dbo.payments
(currentdate, ArrivalDate, DepartureDate, deductioninfo, descr, Type, NumberOfRoom,
 Rate, Charge, GST, Bed, Nights, totalamount, reg_id, payment_status, hid, cb_status,
 room_no, res_status, hotel_id, ipAddress, systemUser, systemName, discount, rateplan, rateplanname,
 category_id, room_adults, room_children, room_infants)
OUTPUT INSERTED.ID
VALUES
(@currentdate,@arrival,@departure,@deduction,@descr,@type,@rooms,@rate,@charge,@gst,@bed,@nights,@total,
 @reg,'','','',@room,@status,@hotel,@ip,@systemUser,@systemName,@discount,@rateplan,@rateplanname,
 @category_id,@room_adults,@room_children,@room_infants);";
            int insertedId;
            operationStage = "inserting the room/service charge into payments";
            await using (var cmd = new SqlCommand(sql, cn, tx))
            {
                cmd.Parameters.Add("@currentdate", SqlDbType.DateTime).Value = _hotelClock.GetHotelNow(hotelId);
                cmd.Parameters.Add("@arrival", SqlDbType.VarChar, 50).Value = FmtLegacyDate(arrival);
                cmd.Parameters.Add("@departure", SqlDbType.VarChar, 50).Value = FmtLegacyDate(departure);
                cmd.Parameters.Add("@deduction", SqlDbType.VarChar, 500).Value = Db(request.DeductionInfo);
                cmd.Parameters.Add("@descr", SqlDbType.VarChar, 150).Value = description;
                cmd.Parameters.Add("@type", SqlDbType.VarChar, 150).Value = type;
                cmd.Parameters.Add("@rooms", SqlDbType.VarChar, 50).Value = Math.Max(1, request.NumberOfRooms).ToString(CultureInfo.InvariantCulture);
                cmd.Parameters.Add("@rate", SqlDbType.Decimal).Value = storedRate;
                cmd.Parameters.Add("@charge", SqlDbType.Decimal).Value = charge;
                cmd.Parameters.Add("@gst", SqlDbType.Decimal).Value = gst;
                cmd.Parameters.Add("@bed", SqlDbType.Decimal).Value = bed;
                cmd.Parameters.Add("@nights", SqlDbType.Decimal).Value = stayCount;
                cmd.Parameters.Add("@total", SqlDbType.Decimal).Value = total;
                cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = request.RegId.Trim();
                cmd.Parameters.Add("@room", SqlDbType.VarChar, 50).Value = Db(request.RoomNo);
                cmd.Parameters.Add("@status", SqlDbType.VarChar, 30).Value = rowStatus;
                cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                cmd.Parameters.Add("@ip", SqlDbType.VarChar, 64).Value = Db(ip);
                cmd.Parameters.Add("@systemUser", SqlDbType.VarChar, 150).Value = Db(userName);
                cmd.Parameters.Add("@systemName", SqlDbType.VarChar, 150).Value = Environment.MachineName;
                cmd.Parameters.Add("@discount", SqlDbType.Decimal).Value = discount;
                cmd.Parameters.Add("@rateplan", SqlDbType.VarChar, 100).Value = monthWise && isRoomRent ? "Monthly" : Db(request.RatePlanId);
                cmd.Parameters.Add("@rateplanname", SqlDbType.VarChar, 150).Value = monthWise && isRoomRent ? "Monthly" : Db(request.RatePlanName);
                cmd.Parameters.Add("@category_id", SqlDbType.VarChar, 100).Value = isRoomRent
                    ? Db(occupancyLimits?.CategoryId ?? request.CategoryId)
                    : DBNull.Value;
                cmd.Parameters.Add("@room_adults", SqlDbType.Int).Value = isRoomRent ? request.RoomAdults : 0;
                cmd.Parameters.Add("@room_children", SqlDbType.Int).Value = isRoomRent ? request.RoomChildren : 0;
                cmd.Parameters.Add("@room_infants", SqlDbType.Int).Value = isRoomRent ? request.RoomInfants : 0;
                insertedId = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
            }

            operationStage = "updating room occupancy and rate details";
            if (isRoomRent)
            {
                await using var room = new SqlCommand(@"
UPDATE dbo.RoomsTB SET room_status='Occupied'
WHERE Hotel_id=@hotel AND room_no=@room;", cn, tx);
                room.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                room.Parameters.Add("@room", SqlDbType.VarChar, 50).Value = request.RoomNo.Trim();
                await room.ExecuteNonQueryAsync(ct);

                if (!monthWise && request.RatePlanId.Length > 0)
                {
                    // Occupancy validation already resolved this category before the transaction.
                    // Reuse that ID instead of performing another category lookup on every Add.
                    var categoryIdForSnapshot = occupancyLimits?.CategoryId ?? request.CategoryId ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(categoryIdForSnapshot))
                        categoryIdForSnapshot = await GetCategoryIdInternalAsync(cn, tx, hotelId, request.Category, ct);
                    var snapshotQuote = await GetRateQuoteInternalAsync(cn, tx, hotelId, new RateQuoteRequest
                    {
                        RegId = request.RegId,
                        CategoryId = categoryIdForSnapshot,
                        PlanId = request.RatePlanId,
                        ArrivalDate = arrival,
                        DepartureDate = departure
                    }, ct);
                    await StoreRateSnapshotAsync(cn, tx, hotelId, request.RegId, categoryIdForSnapshot, request.RatePlanId, snapshotQuote, ct);
                }
            }

            if (isRoomRent)
                await SyncMasterGuestCountsFromRoomOccupancyAsync(cn, tx, hotelId, request.RegId, ct);

            // Update the financial summary once and reuse the resulting totals for the AJAX response.
            // Previously Add Room recalculated the same totals again a few lines later.
            operationStage = "recalculating payment totals";
            var refreshedTotals = await UpdatePaymentTotalsAsync(
                cn, tx, hotelId, request.RegId, ct, roundTotalOverride: hotelSettings.IsRoundTotal);
            operationStage = "writing the detailed reservation history to Reserv_log";
            await InsertReservationActionLogAsync(cn, tx, hotelId, userId, userName, ip, request.RegId,
                isRoomRent ? "ADD ROOM" : (wasCheckedOut ? "ADD SERVICE AFTER CHECK OUT" : "ADD SERVICE"),
                $"{(isRoomRent ? "Room" : "Service")}: {request.RoomNo} ({request.Category}); " +
                $"{arrival:dd MMM yyyy} to {departure:dd MMM yyyy}; " +
                $"Rate plan: {request.RatePlanName}; Total: {total:0.00}", ct);

            if (wasCheckedOut && refreshedTotals.GrandTotal < 0)
                return CheckInOperationResult.Fail("This adjustment would make the reservation total negative.");

            // Build the response snapshot inside the same transaction.  This avoids a second
            // request after Add and guarantees the row/totals returned to the browser match
            // exactly what is committed below.
            operationStage = "reading the inserted charge";
            var addedRow = await GetChargeRowAsync(cn, tx, hotelId, request.RegId, insertedId, ct);
            if (addedRow != null)
            {
                addedRow.CanSelectForCheckIn = addedRow.Description.Equals("Room Rent", StringComparison.OrdinalIgnoreCase) && IsReservation(addedRow.ReservationStatus);
                addedRow.SelectedForCheckIn = addedRow.CanSelectForCheckIn;
                addedRow.CanEditRate = permissions.HasAction("UpdateRate") && !IsCheckedOut(addedRow.ReservationStatus);
                addedRow.CanEditDiscount = CanEditRoomDiscount(permissions, addedRow.Description, addedRow.ReservationStatus);
                addedRow.CanChangeRoom = permissions.HasAny("ChangeRoom", "ChangeReservationRoom", "btnChangeReservationRoom")
                    && addedRow.Description.Equals("Room Rent", StringComparison.OrdinalIgnoreCase)
                    && addedRow.RoomNo.Length > 0
                    && IsReservation(addedRow.ReservationStatus);
                addedRow.CanDelete = !wasCheckedOut && permissions.HasAction("DeleteRoom") && CanDeleteByStatus(permissions, addedRow.ReservationStatus);
                addedRow.DeleteLockTitle = addedRow.CanDelete ? string.Empty : DeleteLockTitle(permissions, addedRow.ReservationStatus);
            }
            operationStage = "committing the charge transaction";
            await tx.CommitAsync(ct);

            if (isRoomRent)
            {
                try
                {
                    // Occupancy validation already resolved the category id; do not open a new
                    // SQL connection and look it up again only for the background availability job.
                    var categoryId = occupancyLimits?.CategoryId ?? request.CategoryId ?? string.Empty;
                    QueueAvailability(hotelId, hotelName, userId, userName, ip, arrival, departure, categoryId);
                }
                catch (Exception queueEx)
                {
                    _logger.LogDebug(queueEx, "Room was added but availability refresh could not be queued for {RegId}.", request.RegId);
                }
            }

            return CheckInOperationResult.Ok(
                isRoomRent && IsCheckIn(currentStatus)
                    ? "Room added. Select it in the grid and click Check-In when the room is ready."
                    : (isRoomRent ? "Room added." : "Service/charge added."),
                request.RegId, insertedId, data: new { status = rowStatus, charge = addedRow, totals = refreshedTotals });
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync(ct);
            _logger.LogError(ex, "AddCharge failed for {RegId} during {OperationStage}.", request.RegId, operationStage);
            // SQL Server 8152/2628 identifies a text-field overflow. Provide the
            // statement stage so the correct column can be fixed, without
            // suppressing the required audit or accidentally committing the charge.
            if (ex is SqlException sqlError && (sqlError.Number == 8152 || sqlError.Number == 2628))
                return CheckInOperationResult.Fail(
                    $"Unable to add the charge: a SQL text field is too short while {operationStage}. " +
                    "Run the supplied database-column diagnostic. " + sqlError.Message);
            return CheckInOperationResult.Fail("Unable to add the charge. " + ex.Message);
        }
    }

    public async Task<CheckInOperationResult> DeleteChargeAsync(
        string hotelId, string hotelName, string userId, string userName, string ip,
        string regId, int paymentId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(regId) || paymentId <= 0) return CheckInOperationResult.Fail("Invalid charge.");
        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        var permissions = await LoadPermissionsAsync(cn, hotelId, userId, ct);

        await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(ct);
        try
        {
            if(await CorporateLedgerSql.TransferredAsync(cn,tx,hotelId,regId,ct)>0)
                return CheckInOperationResult.Fail("Reconcile the company invoice before changing this folio.");
            await ReservationChangeAudit.CaptureBeforeAsync(cn, tx, hotelId, regId, ct);
            var row = await GetChargeRowAsync(cn, tx, hotelId, regId, paymentId, ct);
            if (row == null) return CheckInOperationResult.Fail("The charge no longer exists.");
            if (IsCheckedOut(row.ReservationStatus))
                return CheckInOperationResult.Fail("Checked-out stays are read-only. Rooms/services cannot be deleted.");
            if (!CanDeleteByStatus(permissions, row.ReservationStatus))
                return CheckInOperationResult.Fail(DeleteLockTitle(permissions, row.ReservationStatus));

            await using (var cmd = new SqlCommand("DELETE FROM dbo.payments WHERE ID=@id AND hotel_id=@hotel AND reg_id=@reg", cn, tx))
            {
                cmd.Parameters.Add("@id", SqlDbType.Int).Value = paymentId;
                cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId.Trim();
                await cmd.ExecuteNonQueryAsync(ct);
            }

            if (row.Description.Equals("Room Rent", StringComparison.OrdinalIgnoreCase) && row.RoomNo.Length > 0)
            {
                await using var room = new SqlCommand(@"
UPDATE dbo.RoomsTB SET room_status='Available'
WHERE Hotel_id=@hotel AND room_no=@room
  AND NOT EXISTS
  (
      SELECT 1 FROM dbo.payments p
      WHERE p.hotel_id=@hotel AND LTRIM(RTRIM(ISNULL(p.room_no,'')))=@room
        AND ISNULL(p.descr,'')='Room Rent'
        AND LOWER(LTRIM(RTRIM(ISNULL(p.res_status,'')))) NOT IN ('check out','checkout','checked out','cancelled','canceled')
  );", cn, tx);
                room.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                room.Parameters.Add("@room", SqlDbType.VarChar, 50).Value = row.RoomNo;
                await room.ExecuteNonQueryAsync(ct);
            }

            if (row.Description.Equals("Room Rent", StringComparison.OrdinalIgnoreCase))
                await SyncMasterGuestCountsFromRoomOccupancyAsync(cn, tx, hotelId, regId, ct);

            await UpdatePaymentTotalsAsync(cn, tx, hotelId, regId, ct);
            await InsertReservationActionLogAsync(cn, tx, hotelId, userId, userName, ip, regId,
                row.Description.Equals("Room Rent", StringComparison.OrdinalIgnoreCase) ? "DELETE ROOM" : "DELETE SERVICE",
                $"{(row.Description.Equals("Room Rent", StringComparison.OrdinalIgnoreCase) ? "Room" : "Service")}: {row.RoomNo} ({row.Category}); " +
                $"{row.ArrivalDate:dd MMM yyyy} to {row.DepartureDate:dd MMM yyyy}", ct);
            var refreshedTotals = await LoadTotalsAsync(cn, tx, hotelId, regId, await IsRoundTotalAsync(cn, tx, hotelId, ct), ct);
            await tx.CommitAsync(ct);

            if (row.Description.Equals("Room Rent", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var categoryId = await GetCategoryIdAsync(hotelId, row.Category, ct);
                    QueueAvailability(hotelId, hotelName, userId, userName, ip,
                        row.ArrivalDate ?? _hotelClock.GetHotelToday(hotelId),
                        row.DepartureDate ?? _hotelClock.GetHotelToday(hotelId).AddDays(1), categoryId);
                }
                catch (Exception queueEx)
                {
                    _logger.LogDebug(queueEx, "Room was deleted but availability refresh could not be queued for {RegId}.", regId);
                }
            }

            // Return the new totals with the delete response.  The client removes the row
            // locally and updates Charges & Payment immediately, avoiding a page refresh.
            return CheckInOperationResult.Ok("Charge deleted.", regId, data: new
            {
                deletedId = paymentId,
                roomNo = row.RoomNo,
                category = row.Category,
                totals = refreshedTotals
            });
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync(ct);
            _logger.LogError(ex, "DeleteCharge failed for payment {PaymentId}.", paymentId);
            return CheckInOperationResult.Fail("Unable to delete this charge. " + ex.Message);
        }
    }

    public async Task<CheckInOperationResult> UpdateChargeRateAsync(
        string hotelId, string userId, string userName, string ip, UpdateChargeRateRequest request, CancellationToken ct = default)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.RegId) || request.PaymentId <= 0 || request.Rate < 0)
            return CheckInOperationResult.Fail("Invalid rate.");

        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        var permissions = await LoadPermissionsAsync(cn, hotelId, userId, ct);
        if (!permissions.HasAction("UpdateRate"))
            return CheckInOperationResult.Fail("You do not have permission to update rates.");

        await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        try
        {
            if(await CorporateLedgerSql.TransferredAsync(cn,tx,hotelId,request.RegId,ct)>0)
                return CheckInOperationResult.Fail("Reconcile the company invoice before changing this folio.");
            await ReservationChangeAudit.CaptureBeforeAsync(cn, tx, hotelId, request.RegId, ct);
            var row = await GetChargeRowAsync(cn, tx, hotelId, request.RegId, request.PaymentId, ct);
            if (row == null) return CheckInOperationResult.Fail("Charge not found.");
            if (IsCheckedOut(row.ReservationStatus))
                return CheckInOperationResult.Fail("Checked-out charges cannot be edited.");
            // The Check-In grid permits rate edits before check-in as well as during the stay.
            // Do not silently accept cancelled, no-show or otherwise inactive charges.
            var rateStatus = NormalizeStatus(row.ReservationStatus);
            if (rateStatus is not ("reservation" or "reserved" or "provisional" or "checkin" or "checkedin"))
                return CheckInOperationResult.Fail("Only reserved or checked-in room rates can be edited.");

            var taxSettings = await LoadTaxSettingsAsync(cn, hotelId, ct, tx);
            var isRoomRent = row.Description.Equals("Room Rent", StringComparison.OrdinalIgnoreCase);
            var stayCount = Math.Max(1m, row.Nights);
            var oldBase = row.Charge != 0m ? row.Charge : (isRoomRent ? row.Rate * stayCount : row.Rate);
            var oldNightly = isRoomRent && stayCount > 0m
                ? Math.Round(oldBase / stayCount, 2, MidpointRounding.AwayFromZero)
                : row.Rate;
            var newBase = isRoomRent
                ? Math.Round(request.Rate * stayCount, 2, MidpointRounding.AwayFromZero)
                : Math.Round(request.Rate, 2, MidpointRounding.AwayFromZero);

            var gstPct = taxSettings.GstPercent > 0m ? taxSettings.GstPercent
                : (oldBase > 0m && row.Gst > 0m ? row.Gst / oldBase * 100m : 0m);
            var bedPct = taxSettings.BedTaxPercent > 0m ? taxSettings.BedTaxPercent
                : (oldBase > 0m && row.BedTax > 0m ? row.BedTax / oldBase * 100m : 0m);
            var taxableRate = Math.Max(0m, newBase - row.Discount);
            var gst = row.Gst > 0m ? Math.Round(taxableRate * gstPct / 100m, 2, MidpointRounding.AwayFromZero) : 0m;
            var bed = row.BedTax > 0m ? Math.Round(taxableRate * bedPct / 100m, 2, MidpointRounding.AwayFromZero) : 0m;
            var total = Math.Round(taxableRate + gst + bed, 2, MidpointRounding.AwayFromZero);

            await using (var cmd = new SqlCommand(@"
UPDATE dbo.payments
SET Rate=@rate, Charge=@charge, GST=@gst, Bed=@bed, totalamount=@total
WHERE ID=@id
  AND hotel_id=@hotel
  AND reg_id=@reg
  AND LTRIM(RTRIM(ISNULL(descr,'')))=LTRIM(RTRIM(@descr))
  -- Reservations can be edited before check-in, too. Keep the original
  -- status as an optimistic concurrency guard; do not modify a row whose
  -- state changed while the user was saving.
  AND LOWER(LTRIM(RTRIM(ISNULL(res_status,'')))) IN
      ('reservation','reserved','provisional','check in','checked in','checkin')
  AND LOWER(LTRIM(RTRIM(ISNULL(res_status,''))))=@expectedStatus;", cn, tx))
            {
                // WebForms persists the full room-base amount in both Rate and Charge.
                // request.Rate is the user-facing nightly rate, so multiply by Nights first.
                cmd.Parameters.Add("@rate", SqlDbType.Decimal).Value = newBase;
                cmd.Parameters.Add("@charge", SqlDbType.Decimal).Value = newBase;
                cmd.Parameters.Add("@gst", SqlDbType.Decimal).Value = gst;
                cmd.Parameters.Add("@bed", SqlDbType.Decimal).Value = bed;
                cmd.Parameters.Add("@total", SqlDbType.Decimal).Value = total;
                cmd.Parameters.Add("@id", SqlDbType.Int).Value = request.PaymentId;
                cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = request.RegId.Trim();
                cmd.Parameters.Add("@descr", SqlDbType.VarChar, 150).Value = row.Description;
                cmd.Parameters.Add("@expectedStatus", SqlDbType.VarChar, 50).Value = row.ReservationStatus.Trim().ToLowerInvariant();
                var affected = await cmd.ExecuteNonQueryAsync(ct);
                if (affected != 1)
                    throw new InvalidOperationException("The rate row changed before the update completed. Please try again.");
            }

            await UpdatePaymentTotalsAsync(cn, tx, hotelId, request.RegId, ct);
            var totals = await LoadTotalsAsync(cn, tx, hotelId, request.RegId,
                await IsRoundTotalAsync(cn, tx, hotelId, ct), ct);

            await InsertReservationActionLogAsync(cn, tx, hotelId, userId, userName, ip, request.RegId, "RATE CHANGE",
                $"Room {row.RoomNo}: nightly rate {oldNightly:0.00} → {request.Rate:0.00}; " +
                $"New total: {total:0.00}", ct);

            await tx.CommitAsync(ct);
            return CheckInOperationResult.Ok("Rate updated.", request.RegId,
                data: new { paymentId=request.PaymentId, rate=Math.Round(request.Rate,2), charge=newBase, gst, bedTax=bed, discount=row.Discount, total, totals });
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync(ct);
            _logger.LogError(ex, "Rate update failed for {RegId}, payment {PaymentId}.", request.RegId, request.PaymentId);
            return CheckInOperationResult.Fail("Unable to update rate. " + ex.Message);
        }
    }

    private static bool CanEditRoomDiscount(PermissionState permissions, string description, string status)
        => permissions.HasAny("Discount", "discount", "divdiscount")
           && description.Equals("Room Rent", StringComparison.OrdinalIgnoreCase)
           && NormalizeStatus(status) is ("reservation" or "reserved" or "provisional" or "checkin" or "checkedin");

    public async Task<CheckInOperationResult> UpdateChargeDiscountAsync(
        string hotelId, string userId, string userName, string ip, UpdateChargeDiscountRequest request, CancellationToken ct = default)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.RegId) || request.PaymentId <= 0 ||
            !request.Discount.HasValue || request.Discount.Value < 0m)
            return CheckInOperationResult.Fail("Enter a valid non-negative discount.");

        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        var permissions = await LoadPermissionsAsync(cn, hotelId, userId, ct);
        if (!permissions.HasAny("Discount", "discount", "divdiscount"))
            return CheckInOperationResult.Fail("You do not have permission to update discounts.");

        await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        try
        {
            if(await CorporateLedgerSql.TransferredAsync(cn,tx,hotelId,request.RegId,ct)>0)
                return CheckInOperationResult.Fail("Reconcile the company invoice before changing this folio.");
            await ReservationChangeAudit.CaptureBeforeAsync(cn, tx, hotelId, request.RegId, ct);
            var row = await GetChargeRowAsync(cn, tx, hotelId, request.RegId, request.PaymentId, ct);
            if (row == null || !CanEditRoomDiscount(permissions, row.Description, row.ReservationStatus))
                return CheckInOperationResult.Fail("Only active Room Rent discounts can be edited.");
            var reservationStatus = await GetReservationStatusAsync(cn, tx, hotelId, request.RegId, ct);
            if (IsCheckedOut(reservationStatus))
                return CheckInOperationResult.Fail("Checked-out stays are read-only.");

            // Rate and Charge are full-stay base amounts in this grid. Do not change either.
            var baseAmount = row.Charge != 0m ? row.Charge : row.Rate;
            var discount = Math.Round(request.Discount.Value, 2, MidpointRounding.AwayFromZero);
            if (baseAmount < 0m || discount > baseAmount)
                return CheckInOperationResult.Fail("Discount cannot exceed the room amount.");
            if (discount == row.Discount)
                return CheckInOperationResult.Fail("Discount is unchanged.");

            var oldTaxable = Math.Max(0m, baseAmount - row.Discount);
            var taxable = baseAmount - discount;
            // Preserve tax applicability and the row's effective tax percentages, including
            // payment-method-specific GST. Taxes that were not applied remain zero.
            var gst = oldTaxable > 0m && row.Gst > 0m
                ? Math.Round(taxable * row.Gst / oldTaxable, 2, MidpointRounding.AwayFromZero) : 0m;
            var bed = oldTaxable > 0m && row.BedTax > 0m
                ? Math.Round(taxable * row.BedTax / oldTaxable, 2, MidpointRounding.AwayFromZero) : 0m;
            var total = Math.Round(taxable + gst + bed, 2, MidpointRounding.AwayFromZero);

            await using (var cmd = new SqlCommand(@"
UPDATE dbo.payments SET discount=@discount,GST=@gst,Bed=@bed,totalamount=@total
WHERE ID=@id AND hotel_id=@hotel AND reg_id=@reg
  AND LTRIM(RTRIM(ISNULL(descr,'')))='Room Rent'
  AND LOWER(LTRIM(RTRIM(ISNULL(res_status,''))))=@expectedStatus;", cn, tx))
            {
                cmd.Parameters.Add("@discount", SqlDbType.Decimal).Value = discount;
                cmd.Parameters.Add("@gst", SqlDbType.Decimal).Value = gst;
                cmd.Parameters.Add("@bed", SqlDbType.Decimal).Value = bed;
                cmd.Parameters.Add("@total", SqlDbType.Decimal).Value = total;
                cmd.Parameters.Add("@id", SqlDbType.Int).Value = request.PaymentId;
                cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = request.RegId.Trim();
                cmd.Parameters.Add("@expectedStatus", SqlDbType.VarChar, 50).Value = row.ReservationStatus.Trim().ToLowerInvariant();
                if (await cmd.ExecuteNonQueryAsync(ct) != 1)
                    throw new InvalidOperationException("The discount row changed before save. Please refresh and try again.");
            }
            await UpdatePaymentTotalsAsync(cn, tx, hotelId, request.RegId, ct, requireUpdate: true);
            var totals = await LoadTotalsAsync(cn, tx, hotelId, request.RegId,
                await IsRoundTotalAsync(cn, tx, hotelId, ct), ct);
            await InsertReservationActionLogAsync(cn, tx, hotelId, userId, userName, ip, request.RegId, "DISCOUNT CHANGE",
                $"Room {row.RoomNo}: discount {row.Discount:0.00} → {discount:0.00}; new total: {total:0.00}", ct);
            await tx.CommitAsync(ct);
            return CheckInOperationResult.Ok("Discount updated.", request.RegId,
                data: new { paymentId=request.PaymentId, discount, gst, bedTax=bed, total, totals });
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync(ct);
            _logger.LogError(ex, "Discount update failed for {RegId}, payment {PaymentId}.", request.RegId, request.PaymentId);
            return CheckInOperationResult.Fail("Unable to update discount. " + ex.Message);
        }
    }

    public async Task<CheckInOperationResult> UpdateChargeGuestNameAsync(
        string hotelId, string userId, string userName, string ip, UpdateChargeGuestNameRequest request, CancellationToken ct = default)
    {
        if (request.PaymentId <= 0) return CheckInOperationResult.Fail("Invalid payment row.");
        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        var currentStatus = await GetReservationStatusAsync(cn, null, hotelId, request.RegId, ct);
        if (IsCheckedOut(currentStatus))
            return CheckInOperationResult.Fail("Checked-out room guest details are read-only.");
        await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(ct);
        try
        {
            await ReservationChangeAudit.CaptureBeforeAsync(cn, tx, hotelId, request.RegId, ct);
            await using var cmd = new SqlCommand(@"
UPDATE dbo.payments SET guestname=@guest
WHERE ID=@id AND hotel_id=@hotel AND reg_id=@reg
  AND LOWER(LTRIM(RTRIM(ISNULL(res_status,'')))) NOT IN ('check out','checkout','checked out');", cn, tx);
            cmd.Parameters.Add("@guest", SqlDbType.VarChar, 200).Value = Db(request.GuestName);
            cmd.Parameters.Add("@id", SqlDbType.Int).Value = request.PaymentId;
            cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = request.RegId;
            var count = await cmd.ExecuteNonQueryAsync(ct);
            if (count == 0)
            {
                await tx.RollbackAsync(ct);
                return CheckInOperationResult.Fail("Payment row not found.");
            }
            await InsertReservationActionLogAsync(cn, tx, hotelId, userId, userName, ip, request.RegId, "UPDATE GUEST NAME",
                "Room guest name updated", ct);
            await tx.CommitAsync(ct);
            return CheckInOperationResult.Ok("Room guest name updated.", request.RegId,
                data: new { paymentId = request.PaymentId, guestName = (request.GuestName ?? string.Empty).Trim() });
        }
        catch (Exception ex)
        {
            try { await tx.RollbackAsync(ct); } catch { }
            _logger.LogError(ex, "Unable to update room guest name for {RegId}.", request.RegId);
            return CheckInOperationResult.Fail("Unable to update room guest name. " + ex.Message);
        }
    }

    public async Task<IReadOnlyList<LookupOption>> GetRoomChangeOptionsAsync(
        string hotelId, string userId, int paymentId, CancellationToken ct = default, bool isCouncil = false)
    {
        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        var permissions = await LoadPermissionsAsync(cn, hotelId, userId, ct);
        if (!permissions.HasAny("ChangeRoom", "ChangeReservationRoom", "btnChangeReservationRoom"))
            return Array.Empty<LookupOption>();

        var row = await GetChargeRowAsync(cn, null, hotelId, string.Empty, paymentId, ct, ignoreReg: true);
        if (row == null
            || !row.Description.Equals("Room Rent", StringComparison.OrdinalIgnoreCase)
            || !IsReservation(row.ReservationStatus))
            return Array.Empty<LookupOption>();

        var regId = await GetRegIdForPaymentAsync(cn, paymentId, ct);
        var allowDirty = permissions.HasAction("AllowDirty");
        var arrival = row.ArrivalDate ?? _hotelClock.GetHotelToday(hotelId);
        var departure = row.DepartureDate ?? arrival.AddDays(1);
        var options = await GetRoomChangeOptionsInternalAsync(cn, null, hotelId, regId, paymentId,
            row.Category, row.RoomNo, arrival, departure, allowDirty, ct);
        if (!isCouncil) return options;
        var allowed = await CouncilRoomAccess.LoadAsync(cn, null, hotelId, userId, ct);
        return options.Where(x => allowed.Contains(x.Value)).ToList();
    }

    public async Task<CheckInOperationResult> ChangeRoomAsync(
        string hotelId, string hotelName, string userId, string userName, string ip,
        ChangeRoomRequest request, CancellationToken ct = default, bool isCouncil = false)
    {
        if (request == null || request.PaymentId <= 0 || string.IsNullOrWhiteSpace(request.RegId) || string.IsNullOrWhiteSpace(request.NewRoomNo))
            return CheckInOperationResult.Fail("Please select an available room.");

        var selectedRoom = request.NewRoomNo.Trim();
        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        var permissions = await LoadPermissionsAsync(cn, hotelId, userId, ct);
        if (!permissions.HasAny("ChangeRoom", "ChangeReservationRoom", "btnChangeReservationRoom"))
            return CheckInOperationResult.Fail("You do not have permission to change a room.");

        await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        try
        {
            await ReservationChangeAudit.CaptureBeforeAsync(cn, tx, hotelId, request.RegId, ct);
            var row = await GetChargeRowAsync(cn, tx, hotelId, request.RegId, request.PaymentId, ct);
            if (row == null || !row.Description.Equals("Room Rent", StringComparison.OrdinalIgnoreCase))
                return CheckInOperationResult.Fail("This Room Rent line is no longer available for editing.");
            if (!IsReservation(row.ReservationStatus))
                return CheckInOperationResult.Fail("Change Room is available only while this room is in Reservation status.");
            if (row.RoomNo.Equals(selectedRoom, StringComparison.OrdinalIgnoreCase))
                return CheckInOperationResult.Fail("Please select a different room.");

            var arrival = row.ArrivalDate ?? _hotelClock.GetHotelToday(hotelId);
            var departure = row.DepartureDate ?? arrival.AddDays(1);
            var allowDirty = permissions.HasAction("AllowDirty");
            var available = await GetRoomChangeOptionsInternalAsync(cn, tx, hotelId, request.RegId, request.PaymentId,
                row.Category, row.RoomNo, arrival, departure, allowDirty, ct);
            if (isCouncil && !(await CouncilRoomAccess.LoadAsync(cn, tx, hotelId, userId, ct)).Contains(selectedRoom))
                return CheckInOperationResult.Fail("The selected room is not assigned to your council account.");
            if (!available.Any(x => x.Value.Equals(selectedRoom, StringComparison.OrdinalIgnoreCase)))
                return CheckInOperationResult.Fail("That room is no longer available. Please select another room.");

            var newCategory = await GetRoomCategoryAsync(cn, tx, hotelId, selectedRoom, ct);
            if (newCategory.Length == 0)
                return CheckInOperationResult.Fail("Selected room does not exist.");
            if (!newCategory.Equals(row.Category, StringComparison.OrdinalIgnoreCase))
                return CheckInOperationResult.Fail("Please select a room from the same room category.");

            await using (var cmd = new SqlCommand(@"
UPDATE dbo.payments
SET room_no=@newRoom
WHERE ID=@id
  AND hotel_id=@hotel
  AND reg_id=@reg
  AND LTRIM(RTRIM(ISNULL(descr,'')))='Room Rent'
  AND LTRIM(RTRIM(ISNULL(room_no,'')))=LTRIM(RTRIM(@oldRoom))
  AND LTRIM(RTRIM(ISNULL([Type],'')))=LTRIM(RTRIM(@category))
  AND LOWER(LTRIM(RTRIM(ISNULL(res_status,'')))) = 'reservation';", cn, tx))
            {
                cmd.Parameters.Add("@newRoom", SqlDbType.VarChar, 50).Value = selectedRoom;
                cmd.Parameters.Add("@id", SqlDbType.Int).Value = request.PaymentId;
                cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = request.RegId.Trim();
                cmd.Parameters.Add("@oldRoom", SqlDbType.VarChar, 50).Value = row.RoomNo;
                cmd.Parameters.Add("@category", SqlDbType.VarChar, 150).Value = row.Category;
                var affected = await cmd.ExecuteNonQueryAsync(ct);
                if (affected != 1)
                    throw new InvalidOperationException("The room line changed before confirmation. Please try again.");
            }

            // WebForms Reservation room-change does not alter RoomsTB status here.
            // The assignment changes only the selected reservation payment row and
            // writes the structured room-change logs.

            var oldCatId = await GetRoomLocalCategoryIdAsync(cn, tx, hotelId, row.RoomNo, row.Category, ct);
            var newCatId = await GetRoomLocalCategoryIdAsync(cn, tx, hotelId, selectedRoom, row.Category, ct);
            var remarks = $"PaymentId: {request.PaymentId} | Stay: {arrival:dd-MMM-yyyy} to {departure:dd-MMM-yyyy} | Room: {row.RoomNo} -> {selectedRoom} | Category: {row.Category} | Status: {row.ReservationStatus}";
            await InsertRoomChangeLogAsync(cn, tx, hotelId, request.RegId.Trim(), oldCatId, newCatId, row.Category,
                row.RoomNo, selectedRoom, userId, userName, ip, remarks, ct);
            await InsertReservationActionLogAsync(cn, tx, hotelId, userId, userName, ip, request.RegId, "ROOM CHANGE", $"Room {row.RoomNo} → {selectedRoom} ({row.Category})", ct);
            await tx.CommitAsync(ct);

            return CheckInOperationResult.Ok($"Room changed successfully from {row.RoomNo} to {selectedRoom}.", request.RegId,
                data: new { paymentId=request.PaymentId, oldRoom=row.RoomNo, newRoom=selectedRoom, category=row.Category });
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync(ct);
            _logger.LogError(ex, "Room change failed for {RegId}, payment {PaymentId}.", request.RegId, request.PaymentId);
            return CheckInOperationResult.Fail("Unable to change room. " + ex.Message);
        }
    }

    public async Task<CheckInOperationResult> RecordPaymentAsync(
        string hotelId, string userId, string userName, string ip,
        RecordCheckInPaymentRequest request, CancellationToken ct = default)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.RegId)) return CheckInOperationResult.Fail("Reservation ID is required.");
        if (CorporateLedgerSql.IsCompanyCredit(request.Method)) return CheckInOperationResult.Fail("Bill to Company is not a guest payment. Use final checkout.");
        if (request.Amount < 0) return CheckInOperationResult.Fail("Paid amount cannot be negative.");
        if (request.Amount > 0 && string.IsNullOrWhiteSpace(request.Method)) return CheckInOperationResult.Fail("Please select a payment method.");

        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        var permissions = await LoadPermissionsAsync(cn, hotelId, userId, ct);
        if (IsCardMethod(request.Method) && !permissions.HasAction("pdq_payment"))
            return CheckInOperationResult.Fail("You do not have card-payment permission.");

        await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(ct);
        try
        {
            // Existing Calendar and Check-In payment routes can settle a billed
            // reservation. The ledger reads the actual payment log, not a second receipt.
            var companyDebt=await CompanyLedgerPayments.DebtAsync(cn,tx,hotelId,request.RegId,ct,forUpdate:true);
            if(companyDebt!=null)
            {
                if(companyDebt.Warning!=null) return CheckInOperationResult.Fail("Review the company ledger payment history before taking another payment.");
                if(request.RoomSecurity>0 || request.Method.Equals("Complementary",StringComparison.OrdinalIgnoreCase))
                    return CheckInOperationResult.Fail("Use a normal payment method for a billed company balance.");
            }
            await ReservationChangeAudit.CaptureBeforeAsync(cn, tx, hotelId, request.RegId, ct);
            var guest = await GetGuestSummaryAsync(cn, tx, hotelId, request.RegId, ct);
            if (guest == null) return CheckInOperationResult.Fail("Guest record not found.");
            // The guest may still have a stale active reservation row after being
            // archived. Give the archived status precedence for payments.
            var archivedStatus = await GetArchivedPaymentStatusAsync(cn, tx, hotelId, request.RegId, ct);
            if (!string.IsNullOrWhiteSpace(archivedStatus)) guest.Status = archivedStatus;
            var totals = await LoadTotalsAsync(cn, tx, hotelId, request.RegId, await IsRoundTotalAsync(cn, tx, hotelId, ct), ct);
            var amount = request.Amount;
            var complementary = request.Method.Equals("Complementary", StringComparison.OrdinalIgnoreCase);
            if (complementary) amount = Math.Max(0m, totals.Remaining);

            if (!complementary && amount > Math.Max(0m, totals.Remaining))
                return CheckInOperationResult.Fail("Cannot save amount more than payable amount.");

            var insertedPaymentLogId = 0;
            var paymentDate = _hotelClock.GetHotelNow(hotelId);
            if (amount > 0)
            {
                var newPaid = totals.PaidAmount + amount;
                var remaining = companyDebt!=null ? Math.Max(0m,companyDebt.Outstanding-amount) : totals.GrandTotal - newPaid;
                var payable = complementary ? 0m : totals.GrandTotal;
                insertedPaymentLogId = await InsertPaymentLogInternalAsync(cn, tx, hotelId, userId, userName, ip, request, guest, totals,
                    amount, payable, newPaid, remaining, ct);
            }

            if (request.RoomSecurity > 0)
            {
                await InsertSecurityMovementInternalAsync(cn, tx, hotelId, userId, userName, ip,
                    new SecurityMovementRequest
                    {
                        RegId = request.RegId,
                        VisitId = request.VisitId,
                        Amount = request.RoomSecurity,
                        Note = request.Note,
                        Method = request.Method.Length > 0 ? request.Method : "Cash",
                        Movement = "deposit"
                    }, ct);
            }

            // Archive-only rows may have prior paid totals in PaymentsUpdateTB
            // but not the original PaymentsLogTB rows. Preserve that baseline.
            var paymentStatusKey = (guest.Status ?? string.Empty)
                .Replace(" ", string.Empty).Replace("-", string.Empty).Replace("_", string.Empty);
            var preserveArchivedBalance = paymentStatusKey.StartsWith("cancel", StringComparison.OrdinalIgnoreCase)
                || paymentStatusKey.Equals("noshow", StringComparison.OrdinalIgnoreCase);
            var updatedTotals = await UpdatePaymentTotalsAsync(cn, tx, hotelId, request.RegId, ct, request.Method,
                paidAfterArchivePayment: preserveArchivedBalance && amount > 0m
                    ? totals.PaidAmount + amount : null,
                requireUpdate: preserveArchivedBalance || companyDebt!=null,
                statusOverride: preserveArchivedBalance || companyDebt!=null ? guest.Status : null);
            await InsertReservationActionLogAsync(cn, tx, hotelId, userId, userName, ip, request.RegId,
                "PAYMENT", $"{request.Method}: {amount:0.00}; security={request.RoomSecurity:0.00}", ct);
            await tx.CommitAsync(ct);

            // A positive recorded payment is refundable when the user has Refund
            // permission. Provider transaction IDs are only required when a provider
            // refund is actually needed; manual methods (Cash, Bank Transfer, Cheque,
            // manual card entries, etc.) are refunded locally in the PMS.
            var canRefund =
                insertedPaymentLogId > 0 &&
                amount > 0m &&
                companyDebt==null &&
                permissions.HasAction("Refund");

            return CheckInOperationResult.Ok(
                "Payment recorded successfully.",
                request.RegId,
                insertedPaymentLogId,
                data: new
                {
                    totals = updatedTotals,
                    payment = insertedPaymentLogId > 0 ? new
                    {
                        id = insertedPaymentLogId,
                        date = paymentDate,
                        amount,
                        method = request.Method ?? string.Empty,
                        receipt = request.ReceiptUrl ?? string.Empty,
                        paymentId = request.PaymentId ?? string.Empty,
                        chargeId = request.ChargeId ?? string.Empty,
                        status = string.IsNullOrWhiteSpace(guest.Status) ? "reservation" : guest.Status,
                        userName,
                        ipAddress = ip,
                        systemName = Environment.MachineName,
                        remainingRefundable = canRefund ? Math.Abs(amount) : 0m,
                        canRefund
                    } : null
                });
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync(ct);
            _logger.LogError(ex, "RecordPayment failed for {RegId}.", request.RegId);
            return CheckInOperationResult.Fail("Unable to record payment. " + ex.Message);
        }
    }

    public async Task<IReadOnlyList<LookupOption>> GetPaymentMethodsAsync(string hotelId, CancellationToken ct = default)
    {
        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        return (await LoadSimpleLookupAsync(cn,
            "SELECT method FROM dbo.PaymentMethodTB WHERE hotel_id=@hotel AND NULLIF(LTRIM(RTRIM(method)),'') IS NOT NULL AND LOWER(LTRIM(RTRIM(method))) NOT IN ('credit','bill to company','credit / bill to company','credit/bill to company') ORDER BY orderid,method",
            "method", hotelId, ct)).ToList();
    }

    private static async Task<bool> ConfiguredPaymentMethodAsync(
        SqlConnection cn, SqlTransaction? tx, string hotelId, string method, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(method) || method.Length > 100 || CorporateLedgerSql.IsCompanyCredit(method)) return false;
        await using var cmd = new SqlCommand(@"
SELECT TOP (1) 1 FROM dbo.PaymentMethodTB
WHERE hotel_id=@hotel AND LOWER(LTRIM(RTRIM(method)))=LOWER(@method);", cn, tx);
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@method", SqlDbType.VarChar, 100).Value = method.Trim();
        return await cmd.ExecuteScalarAsync(ct) != null;
    }

    // The past-payment insert and in-place edit are deliberately separate from
    // RecordPaymentAsync. Neither invokes a provider, and both require permission
    // even for a checked-out reservation.
    public Task<CheckInOperationResult> AddPastPaymentAsync(
        string hotelId, string userId, string userName, string ip,
        AddPastPaymentRequest request, CancellationToken ct = default)
        => PostHistoricalManualPaymentAsync(hotelId, userId, userName, ip,
            request?.RegId ?? string.Empty, request?.PaymentDate ?? default,
            request?.Amount ?? 0m, request?.Method ?? string.Empty,
            request?.Reason ?? string.Empty, 0, 0m, false, request?.RequestId ?? string.Empty, ct);

    public Task<CheckInOperationResult> AdjustRecordedPaymentAsync(
        string hotelId, string userId, string userName, string ip,
        AdjustRecordedPaymentRequest request, CancellationToken ct = default)
        => EditManualRecordedPaymentAsync(hotelId, userId, userName, ip, request, ct);

    // Updates the EXISTING manually entered payment. No additional PaymentsLogTB
    // row is inserted. Every overwritten amount and method is kept in Reserv_log.
    private async Task<CheckInOperationResult> EditManualRecordedPaymentAsync(
        string hotelId, string userId, string userName, string ip,
        AdjustRecordedPaymentRequest request, CancellationToken ct)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.RegId) || request.RegId.Length > 50
            || request.LogId <= 0 || request.NewAmount <= 0m
            || request.NewAmount != decimal.Round(request.NewAmount, 2))
            return CheckInOperationResult.Fail("Choose a manual payment and enter a valid corrected amount.");
        var regId = request.RegId.Trim();
        var reason = (request.Reason ?? string.Empty).Trim();
        var selectedMethod = (request.Method ?? string.Empty).Trim();
        if (reason.Length < 5 || reason.Length > 500)
            return CheckInOperationResult.Fail("Enter a reason of 5 to 500 characters.");
        if (!Guid.TryParse(request.RequestId, out _))
            return CheckInOperationResult.Fail("Invalid operation ID. Reopen the payment form.");
        // PMS payment timestamps are hotel-local wall-clock values (no client UTC conversion).
        // Changing the date moves this transaction to the selected reporting period.
        if (request.ChangePaymentDate &&
            (request.PaymentDate < new DateTime(2000, 1, 1)
             || request.PaymentDate > _hotelClock.GetHotelNow(hotelId)))
            return CheckInOperationResult.Fail("Payment date and time cannot be in the future.");

        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        var rights = await CalendarFinancialPermissions.LoadAsync(cn, hotelId, userId, ct);
        if (!rights.CanAdjustPayment) return CheckInOperationResult.Fail("Adjust Payment permission is required.");
        await using var schema = new SqlCommand(@"
SELECT CASE WHEN OBJECT_ID('dbo.PaymentAdjustmentAuditTB','U') IS NOT NULL
             AND OBJECT_ID('dbo.ManualPaymentEditAuditTB','U') IS NOT NULL
             AND COL_LENGTH('dbo.ManualPaymentEditAuditTB','new_payment_datetime') IS NOT NULL
            THEN 1 ELSE 0 END;", cn);
        if (Convert.ToInt32(await schema.ExecuteScalarAsync(ct) ?? 0, CultureInfo.InvariantCulture) != 1)
            return CheckInOperationResult.Fail("Payment correction database setup is required.");

        await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        try
        {
            if (await CorporateLedgerSql.TransferredAsync(cn,tx,hotelId,regId,ct)>0)
                return CheckInOperationResult.Fail("Reconcile the company invoice before editing guest payments.");
            // Same reservation-level SQL lock as Add Past Payment, so two staff
            // members cannot overwrite each other's adjustment simultaneously.
            await using (var lockCmd = new SqlCommand(@"
DECLARE @result int;
EXEC @result = sp_getapplock @Resource=@resource, @LockMode='Exclusive',
    @LockOwner='Transaction', @LockTimeout=10000;
SELECT @result;", cn, tx))
            {
                lockCmd.Parameters.Add("@resource", SqlDbType.NVarChar, 255).Value =
                    "ORA_PAYMENT_CORRECTION:" + hotelId + ":" + regId;
                if (Convert.ToInt32(await lockCmd.ExecuteScalarAsync(ct) ?? -1, CultureInfo.InvariantCulture) < 0)
                    throw new InvalidOperationException("Payment is currently being edited. Please retry.");
            }
            // A repeated request (for example after a browser/network timeout)
            // must not overwrite this payment a second time or duplicate Guest Log.
            await using (var duplicate = new SqlCommand(@"
SELECT TOP (1) reg_id,payment_log_id FROM dbo.ManualPaymentEditAuditTB WITH (UPDLOCK,HOLDLOCK)
WHERE hotel_id=@hotel AND request_id=@request;", cn, tx))
            {
                duplicate.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                duplicate.Parameters.Add("@request", SqlDbType.UniqueIdentifier).Value = Guid.Parse(request.RequestId);
                await using var reader = await duplicate.ExecuteReaderAsync(ct);
                if (await reader.ReadAsync(ct))
                {
                    var matches = string.Equals(reader.GetString(0), regId, StringComparison.OrdinalIgnoreCase)
                                  && reader.GetInt32(1) == request.LogId;
                    await reader.DisposeAsync();
                    if (!matches) throw new InvalidOperationException("Correction request was already used for another payment.");
                    await tx.CommitAsync(ct);
                    return CheckInOperationResult.Ok("This correction was already saved; no second edit was made.", regId, request.LogId);
                }
            }
            await using (var lockBalance = new SqlCommand(@"
SELECT TOP (1) id FROM dbo.PaymentsUpdateTB WITH (UPDLOCK,HOLDLOCK)
WHERE hotel_id=@hotel AND reg_id=@reg ORDER BY id DESC;", cn, tx))
            {
                lockBalance.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                lockBalance.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
                await lockBalance.ExecuteScalarAsync(ct);
            }
            await ReservationChangeAudit.CaptureBeforeAsync(cn, tx, hotelId, regId, ct);
            var guest = await GetGuestSummaryAsync(cn, tx, hotelId, regId, ct);
            if (guest == null) throw new InvalidOperationException("This reservation does not belong to the selected hotel.");
            var archivedStatus = await GetArchivedPaymentStatusAsync(cn, tx, hotelId, regId, ct);
            if (!string.IsNullOrWhiteSpace(archivedStatus)) guest.Status = archivedStatus;

            var original = await GetPaymentLogRowAsync(cn, tx, hotelId, regId, request.LogId, ct, true);
            if (original == null || original.Amount <= 0m
                || !string.IsNullOrWhiteSpace(original.PaymentId)
                || !string.IsNullOrWhiteSpace(original.ChargeId)
                || !string.IsNullOrWhiteSpace(original.RefundId)
                || !string.IsNullOrWhiteSpace(original.ExternalRefundId)
                || !string.IsNullOrWhiteSpace(original.ReceiptUrl)
                || original.PayMessage.Contains("PI=", StringComparison.OrdinalIgnoreCase)
                || original.PayMessage.Contains("CH=", StringComparison.OrdinalIgnoreCase)
                || original.Name.Equals("Payment Adjustment", StringComparison.OrdinalIgnoreCase)
                || original.Name.Equals("Security Deduction", StringComparison.OrdinalIgnoreCase)
                || original.Name.Equals("Refund", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Only manually recorded payments without provider references can be adjusted.");
            if (await GetRefundedAmountAsync(cn, tx, hotelId, regId,
                original.PaymentId, original.ChargeId, request.LogId, ct) > 0.005m)
                throw new InvalidOperationException("This payment has already been refunded and cannot be overwritten.");

            if (!request.ExpectedPaymentDate.HasValue
                || original.Date != request.ExpectedPaymentDate)
                throw new InvalidOperationException("The payment date/time changed. Refresh and try again.");
            if (!string.IsNullOrWhiteSpace(request.ExpectedMethod)
                && !string.Equals(original.Method, request.ExpectedMethod, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The payment method changed. Refresh and try again.");
            var newPaymentDate = request.ChangePaymentDate ? request.PaymentDate : original.Date!.Value;
            var dateChanged = original.Date != newPaymentDate;
            if (string.IsNullOrWhiteSpace(selectedMethod)) selectedMethod = original.Method;
            if (!await ConfiguredPaymentMethodAsync(cn, tx, hotelId, selectedMethod, ct))
                throw new InvalidOperationException("Select a payment method configured for this hotel.");

            // Older release versions appended separate positive 'Payment Adjustment'
            // rows. Absorb those amounts into this original payment and zero out
            // the legacy rows in the SAME transaction; otherwise the booking would
            // double-count money. These original legacy rows and audit events are
            // preserved for historical review (and are hidden from the payment UI).
            var oldAdjustmentIds = new List<int>();
            decimal oldLegacyDelta = 0m;
            await using (var legacy = new SqlCommand(@"
SELECT a.added_payment_log_id,
       ISNULL(TRY_CONVERT(decimal(18,2),l.paid_amount),0)
FROM dbo.PaymentAdjustmentAuditTB a WITH (UPDLOCK,HOLDLOCK)
JOIN dbo.PaymentsLogTB l WITH (UPDLOCK,HOLDLOCK)
  ON l.hotel_id=a.hotel_id AND l.reg_id=a.reg_id AND l.id=a.added_payment_log_id
WHERE a.hotel_id=@hotel AND a.reg_id=@reg AND a.original_payment_log_id=@id
  AND a.correction_type='INCREASE' AND ISNULL(l.name,'')='Payment Adjustment';", cn, tx))
            {
                legacy.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                legacy.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
                legacy.Parameters.Add("@id", SqlDbType.Int).Value = request.LogId;
                await using var reader = await legacy.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    var legacyId = reader.GetInt32(0);
                    var oldDelta = reader.GetDecimal(1);
                    if (oldDelta <= 0m) continue;
                    oldAdjustmentIds.Add(legacyId);
                    oldLegacyDelta += oldDelta;
                }
            }
            foreach (var legacyId in oldAdjustmentIds)
            {
                if (await GetRefundedAmountAsync(cn, tx, hotelId, regId,
                    string.Empty, string.Empty, legacyId, ct) > 0.005m)
                    throw new InvalidOperationException("A previous adjustment has been refunded. Accounts must review before editing.");
            }

            var previousEffective = original.Amount + oldLegacyDelta;
            if (!request.ExpectedAmount.HasValue || Math.Abs(request.ExpectedAmount.Value - previousEffective) > 0.005m)
                throw new InvalidOperationException("This payment has changed since you opened it. Refresh the reservation and adjust again.");
            var change = request.NewAmount - previousEffective;
            var methodsChanged = !string.Equals(original.Method, selectedMethod, StringComparison.OrdinalIgnoreCase);
            if (change == 0m && !methodsChanged && !dateChanged && oldAdjustmentIds.Count == 0)
            {
                await tx.CommitAsync(ct);
                return CheckInOperationResult.Ok("Payment is already up to date.", regId, request.LogId);
            }
            var totals = await LoadTotalsAsync(cn, tx, hotelId, regId,
                await IsRoundTotalAsync(cn, tx, hotelId, ct), ct);
            if (change > Math.Max(0m, totals.Remaining) + 0.005m)
                throw new InvalidOperationException($"Maximum payment increase is {Math.Max(0m, totals.Remaining):0.00}.");
            if (totals.PaidAmount + change < 0m)
                throw new InvalidOperationException("Correction would make the reservation paid total negative.");

            await using (var overwrite = new SqlCommand(@"
UPDATE dbo.PaymentsLogTB
SET paid_amount=@newAmount, payment_method=@method, currentdate=@paymentDate
WHERE hotel_id=@hotel AND reg_id=@reg AND id=@id;", cn, tx))
            {
                overwrite.Parameters.Add("@newAmount", SqlDbType.VarChar, 50).Value =
                    request.NewAmount.ToString(CultureInfo.InvariantCulture);
                overwrite.Parameters.Add("@method", SqlDbType.VarChar, 100).Value = selectedMethod;
                overwrite.Parameters.Add("@paymentDate", SqlDbType.DateTime).Value = newPaymentDate;
                overwrite.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                overwrite.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
                overwrite.Parameters.Add("@id", SqlDbType.Int).Value = request.LogId;
                if (await overwrite.ExecuteNonQueryAsync(ct) != 1)
                    throw new InvalidOperationException("Original payment could not be updated.");
            }
            foreach (var legacyId in oldAdjustmentIds)
            {
                await using var absorbed = new SqlCommand(@"
UPDATE dbo.PaymentsLogTB SET paid_amount='0'
WHERE hotel_id=@hotel AND reg_id=@reg AND id=@id
  AND ISNULL(name,'')='Payment Adjustment';", cn, tx);
                absorbed.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                absorbed.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
                absorbed.Parameters.Add("@id", SqlDbType.Int).Value = legacyId;
                if (await absorbed.ExecuteNonQueryAsync(ct) != 1)
                    throw new InvalidOperationException("Older adjustment could not be safely consolidated.");
            }

            // A payment correction belongs to the ORIGINAL payment period. The
            // generic UpdatePaymentTotalsAsync helper rewrites currentdate to NOW,
            // which can move the summary into today's reporting period. Instead
            // update financial figures only and retain every existing summary
            // timestamp, check-in/out status, stay dates and other report fields.
            // For archived bookings, totals.PaidAmount is the preserved summary
            // baseline; for active bookings it is the pre-edit ledger total.
            var correctedPaid = totals.PaidAmount + change;
            var correctedRemaining = Math.Round(totals.GrandTotal - correctedPaid, 2);
            await using (var summary = new SqlCommand(@"
UPDATE dbo.PaymentsUpdateTB
SET paid_amount=@paid, remaining_amount=@remaining, payment_method=@method
WHERE hotel_id=@hotel AND reg_id=@reg;", cn, tx))
            {
                summary.Parameters.Add("@paid", SqlDbType.VarChar, 50).Value =
                    correctedPaid.ToString(CultureInfo.InvariantCulture);
                summary.Parameters.Add("@remaining", SqlDbType.VarChar, 50).Value =
                    correctedRemaining.ToString(CultureInfo.InvariantCulture);
                summary.Parameters.Add("@method", SqlDbType.VarChar, 100).Value = selectedMethod;
                summary.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                summary.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
                if (await summary.ExecuteNonQueryAsync(ct) < 1)
                    throw new InvalidOperationException("Reservation payment summary is missing; contact accounts before editing.");
            }
            totals.PaidAmount = correctedPaid;
            totals.Remaining = correctedRemaining;
            totals.PaymentMethod = selectedMethod;
            var updated = totals;

            // Keep the old timestamp in the audit even if the operator edited
            // PaymentsLogTB.currentdate. Actual modification time remains separate.
            var correctedAtUtc = DateTime.UtcNow;
            var previousDate = original.Date?.ToString("dd MMM yyyy hh:mm tt", CultureInfo.InvariantCulture) ?? "unknown";
            var resultingDate = newPaymentDate.ToString("dd MMM yyyy hh:mm tt", CultureInfo.InvariantCulture);
            await using (var audit = new SqlCommand(@"
INSERT INTO dbo.ManualPaymentEditAuditTB
(hotel_id,reg_id,payment_log_id,original_payment_datetime,new_payment_datetime,old_amount,old_effective_amount,
 new_amount,delta_amount,old_method,new_method,edited_at_utc,user_id,user_name,ip_address,reason,
 legacy_adjustment_ids,request_id)
VALUES(@hotel,@reg,@logId,@originalAt,@newPaymentAt,@old,@effective,@new,@delta,@oldMethod,@newMethod,
 @editedAt,@user,@userName,@ip,@reason,@legacy,@requestId);", cn, tx))
            {
                audit.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                audit.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
                audit.Parameters.Add("@logId", SqlDbType.Int).Value = request.LogId;
                audit.Parameters.Add("@originalAt", SqlDbType.DateTime2).Value =
                    original.Date.HasValue ? (object)original.Date.Value : DBNull.Value;
                audit.Parameters.Add("@newPaymentAt", SqlDbType.DateTime2).Value = newPaymentDate;
                audit.Parameters.Add("@old", SqlDbType.Decimal).Value = original.Amount;
                audit.Parameters.Add("@effective", SqlDbType.Decimal).Value = previousEffective;
                audit.Parameters.Add("@new", SqlDbType.Decimal).Value = request.NewAmount;
                audit.Parameters.Add("@delta", SqlDbType.Decimal).Value = change;
                audit.Parameters.Add("@oldMethod", SqlDbType.VarChar, 100).Value = original.Method;
                audit.Parameters.Add("@newMethod", SqlDbType.VarChar, 100).Value = selectedMethod;
                audit.Parameters.Add("@editedAt", SqlDbType.DateTime2).Value = correctedAtUtc;
                audit.Parameters.Add("@user", SqlDbType.VarChar, 50).Value = userId;
                audit.Parameters.Add("@userName", SqlDbType.NVarChar, 150).Value = userName;
                audit.Parameters.Add("@ip", SqlDbType.VarChar, 64).Value = ip;
                audit.Parameters.Add("@reason", SqlDbType.NVarChar, 500).Value = reason;
                audit.Parameters.Add("@legacy", SqlDbType.NVarChar, 500).Value = string.Join(",", oldAdjustmentIds);
                audit.Parameters.Add("@requestId", SqlDbType.UniqueIdentifier).Value = Guid.Parse(request.RequestId);
                await audit.ExecuteNonQueryAsync(ct);
            }
            await InsertReservationActionLogAsync(cn, tx, hotelId, userId, userName, ip, regId,
                "PAYMENT_ADJUSTED",
                $"PaymentLog #{request.LogId}; OLD amount {original.Amount:0.00}; " +
                $"previous total {previousEffective:0.00}; NEW amount {request.NewAmount:0.00}; " +
                $"old method {original.Method}; new method {selectedMethod}; " +
                $"OLD payment date/time {previousDate}; NEW payment date/time {resultingDate}; " +
                $"delta {change:+0.00;-0.00;0.00}; " +
                $"edit recorded {correctedAtUtc:yyyy-MM-dd HH:mm:ss} UTC; " +
                $"legacy rows [{string.Join(",", oldAdjustmentIds)}]; reason: {reason}", ct);
            await tx.CommitAsync(ct);
            return CheckInOperationResult.Ok("Manual payment updated. Original amount saved in Guest Log.",
                regId, request.LogId, data: new { totals = updated, previousAmount = original.Amount,
                    previousEffectiveAmount = previousEffective, correctedAmount = request.NewAmount,
                    paymentLogId = request.LogId });
        }
        catch (Exception ex)
        {
            try { await tx.RollbackAsync(ct); } catch { }
            _logger.LogError(ex, "In-place manual payment correction failed for {Hotel} {RegId}", hotelId, regId);
            return CheckInOperationResult.Fail("Payment was not changed. " + ex.Message);
        }
    }

    private static bool HistoricalManualMethod(string? value)
    {
        var method = (value ?? string.Empty).Trim();
        return method.Equals("Cash", StringComparison.OrdinalIgnoreCase)
            || method.Equals("Bank Transfer", StringComparison.OrdinalIgnoreCase)
            || method.Equals("Cheque", StringComparison.OrdinalIgnoreCase)
            || method.Equals("Other", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<CheckInOperationResult> PostHistoricalManualPaymentAsync(
        string hotelId, string userId, string userName, string ip,
        string regId, DateTime selectedDate, decimal amount, string method,
        string reason, int originalLogId, decimal newCorrectedTotal, bool isAdjustment,
        string requestId, CancellationToken ct)
    {
        regId = regId?.Trim() ?? string.Empty;
        reason = reason?.Trim() ?? string.Empty;
        // Adjustments MUST use EditManualRecordedPaymentAsync; this insertion
        // path may never create a delta payment row for an adjustment.
        if (isAdjustment)
            return CheckInOperationResult.Fail("Use the in-place manual payment adjustment endpoint.");
        if (regId.Length == 0 || regId.Length > 50)
            return CheckInOperationResult.Fail("A valid reservation reference is required.");
        if (!Guid.TryParse(requestId, out var operationId))
            return CheckInOperationResult.Fail("Invalid payment operation identifier. Reopen the payment form.");
        if (reason.Length < 5 || reason.Length > 500)
            return CheckInOperationResult.Fail("Enter a reason of 5 to 500 characters.");
        if (selectedDate == default || selectedDate < new DateTime(2000, 1, 1)
            || selectedDate > _hotelClock.GetHotelNow(hotelId))
            return CheckInOperationResult.Fail("Select a valid payment date and time (not in the future).");
        if (!isAdjustment && (string.IsNullOrWhiteSpace(method) || amount <= 0m || amount != decimal.Round(amount, 2)))
            return CheckInOperationResult.Fail("Enter a positive manual payment with a valid amount (two decimals maximum).");
        if (isAdjustment && (originalLogId <= 0 || newCorrectedTotal <= 0m
            || newCorrectedTotal != decimal.Round(newCorrectedTotal, 2)))
            return CheckInOperationResult.Fail("Select a payment and enter a valid corrected total.");

        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        var rights = await CalendarFinancialPermissions.LoadAsync(cn, hotelId, userId, ct);
        if (isAdjustment && !rights.CanAdjustPayment)
            return CheckInOperationResult.Fail("Adjust Payment permission is required.");
        if (!isAdjustment && !rights.CanAddPastPayment)
            return CheckInOperationResult.Fail("Add Past Payment permission is required.");
        if (!isAdjustment && !await ConfiguredPaymentMethodAsync(cn, null, hotelId, method, ct))
            return CheckInOperationResult.Fail("Select a payment method configured for this hotel.");

        // The audit table is intentionally a deployment prerequisite. No correction
        // should be posted without recording who changed it and when.
        await using (var schema = new SqlCommand(
            "SELECT CASE WHEN OBJECT_ID('dbo.PaymentAdjustmentAuditTB','U') IS NOT NULL THEN 1 ELSE 0 END;", cn))
        {
            if (Convert.ToInt32(await schema.ExecuteScalarAsync(ct) ?? 0, CultureInfo.InvariantCulture) != 1)
                return CheckInOperationResult.Fail("Payment correction database setup is required. Contact the administrator.");
        }

        await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        try
        {
            if (await CorporateLedgerSql.TransferredAsync(cn,tx,hotelId,regId,ct)>0)
                return CheckInOperationResult.Fail("Reconcile the company invoice before editing guest payments.");
            // Serialize corrections to the same booking, including two managers
            // attempting to adjust the same original payment simultaneously.
            await using (var lockCmd = new SqlCommand(@"
DECLARE @lockResult int;
EXEC @lockResult = sp_getapplock @Resource=@resource, @LockMode='Exclusive',
    @LockOwner='Transaction', @LockTimeout=10000;
SELECT @lockResult;", cn, tx))
            {
                lockCmd.Parameters.Add("@resource", SqlDbType.NVarChar, 255).Value =
                    "ORA_PAYMENT_CORRECTION:" + hotelId + ":" + regId;
                var lockResult = Convert.ToInt32(await lockCmd.ExecuteScalarAsync(ct) ?? -1, CultureInfo.InvariantCulture);
                if (lockResult < 0) throw new InvalidOperationException("Payment is being updated. Please retry.");
            }
            // A network timeout after committing must not result in another
            // credit when the staff retries the same request.
            await using (var duplicate = new SqlCommand(@"
SELECT TOP (1) added_payment_log_id FROM dbo.PaymentAdjustmentAuditTB WITH (UPDLOCK,HOLDLOCK)
WHERE hotel_id=@hotel AND request_id=@requestId;", cn, tx))
            {
                duplicate.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                duplicate.Parameters.Add("@requestId", SqlDbType.UniqueIdentifier).Value = operationId;
                var prior = await duplicate.ExecuteScalarAsync(ct);
                if (prior != null && prior != DBNull.Value)
                {
                    var previousLogId = Convert.ToInt32(prior, CultureInfo.InvariantCulture);
                    await tx.CommitAsync(ct);
                    return CheckInOperationResult.Ok("This payment was already posted; no duplicate was created.", regId, previousLogId);
                }
            }
            // Read the latest reservation ledger with an update lock, then reload
            // totals inside the same serializable SQL transaction.
            await using (var lockBalance = new SqlCommand(@"
SELECT TOP (1) id FROM dbo.PaymentsUpdateTB WITH (UPDLOCK,HOLDLOCK)
WHERE hotel_id=@hotel AND reg_id=@reg ORDER BY id DESC;", cn, tx))
            {
                lockBalance.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                lockBalance.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
                await lockBalance.ExecuteScalarAsync(ct);
            }
            await ReservationChangeAudit.CaptureBeforeAsync(cn, tx, hotelId, regId, ct);
            var guest = await GetGuestSummaryAsync(cn, tx, hotelId, regId, ct);
            if (guest == null) throw new InvalidOperationException("Reservation was not found for this hotel.");
            var archivedStatus = await GetArchivedPaymentStatusAsync(cn, tx, hotelId, regId, ct);
            if (!string.IsNullOrWhiteSpace(archivedStatus)) guest.Status = archivedStatus;

            decimal? previousEffectiveAmount = null;
            var delta = amount;
            if (isAdjustment)
            {
                var original = await GetPaymentLogRowAsync(cn, tx, hotelId, regId, originalLogId, ct);
                if (original == null || original.Amount <= 0m || !HistoricalManualMethod(original.Method)
                    || !string.IsNullOrWhiteSpace(original.PaymentId)
                    || !string.IsNullOrWhiteSpace(original.ChargeId))
                    throw new InvalidOperationException("Only an original manual Cash, Bank Transfer, Cheque or Other payment can be increased.");

                await using (var validate = new SqlCommand(@"
SELECT TOP (1) ISNULL(name,'') FROM dbo.PaymentsLogTB WITH (UPDLOCK,HOLDLOCK)
WHERE hotel_id=@hotel AND reg_id=@reg AND id=@id;", cn, tx))
                {
                    validate.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                    validate.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
                    validate.Parameters.Add("@id", SqlDbType.Int).Value = originalLogId;
                    var name = Convert.ToString(await validate.ExecuteScalarAsync(ct)) ?? string.Empty;
                    if (name.Equals("Security Deduction", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("Refund", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("Payment Adjustment", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("This ledger entry cannot be adjusted.");
                }
                var alreadyRefunded = await GetRefundedAmountAsync(cn, tx, hotelId, regId,
                    original.PaymentId, original.ChargeId, originalLogId, ct);
                if (alreadyRefunded > 0.005m)
                    throw new InvalidOperationException("This payment has refunds. Review it in the accounts ledger before correction.");

                // The requested corrected total is cumulative; never append the
                // same £50 twice when an original £100 was already corrected to £150.
                decimal previouslyCorrected = original.Amount;
                await using (var last = new SqlCommand(@"
SELECT TOP (1) new_effective_amount FROM dbo.PaymentAdjustmentAuditTB WITH (UPDLOCK,HOLDLOCK)
WHERE hotel_id=@hotel AND reg_id=@reg AND original_payment_log_id=@id
  AND correction_type='INCREASE' ORDER BY id DESC;", cn, tx))
                {
                    last.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                    last.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
                    last.Parameters.Add("@id", SqlDbType.Int).Value = originalLogId;
                    var latest = await last.ExecuteScalarAsync(ct);
                    if (latest != null && latest != DBNull.Value) previouslyCorrected = Convert.ToDecimal(latest, CultureInfo.InvariantCulture);
                }
                // Refunded correction rows cannot be changed via an additional increase.
                await using (var paidBack = new SqlCommand(@"
SELECT COUNT(*) FROM dbo.PaymentAdjustmentAuditTB a
INNER JOIN dbo.PaymentsLogTB r ON r.hotel_id=a.hotel_id AND r.reg_id=a.reg_id
  AND ISNULL(TRY_CONVERT(decimal(18,2),r.paid_amount),0)<0
  AND LTRIM(RTRIM(ISNULL(r.externalrefundid,'')))=CONVERT(varchar(50),a.added_payment_log_id)
WHERE a.hotel_id=@hotel AND a.reg_id=@reg AND a.original_payment_log_id=@id;", cn, tx))
                {
                    paidBack.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                    paidBack.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
                    paidBack.Parameters.Add("@id", SqlDbType.Int).Value = originalLogId;
                    if (Convert.ToInt32(await paidBack.ExecuteScalarAsync(ct) ?? 0, CultureInfo.InvariantCulture) > 0)
                        throw new InvalidOperationException("A previous adjustment has been refunded. Further corrections require accounts review.");
                }
                if (newCorrectedTotal <= previouslyCorrected)
                    throw new InvalidOperationException($"The corrected total must exceed the current £{previouslyCorrected:0.00}. Use Refund for reductions.");
                previousEffectiveAmount = previouslyCorrected;
                delta = newCorrectedTotal - previouslyCorrected;
                method = original.Method;
            }

            var totals = await LoadTotalsAsync(cn, tx, hotelId, regId,
                await IsRoundTotalAsync(cn, tx, hotelId, ct), ct);
            if (delta > Math.Max(0m, totals.Remaining) + 0.005m)
                throw new InvalidOperationException($"Maximum additional payment is {Math.Max(0m, totals.Remaining):0.00}.");
            if (delta <= 0m) throw new InvalidOperationException("The payment adjustment must be positive.");

            var post = new RecordCheckInPaymentRequest
            {
                RegId = regId,
                VisitId = guest.VisitId,
                Method = method,
                Amount = delta,
                Note = reason,
                PayMessage = (isAdjustment ? "Manual payment increase" : "Historical manual payment") + ": " + reason
            };
            // Store the exact chosen hotel-local date AND time in PaymentsLogTB.currentdate.
            var postingDate = selectedDate;
            var logId = await InsertPaymentLogInternalAsync(cn, tx, hotelId, userId,
                userName, ip, post, guest, totals, delta, totals.GrandTotal,
                totals.PaidAmount + delta, totals.GrandTotal - totals.PaidAmount - delta,
                ct, postingDate, isAdjustment ? "Payment Adjustment" : null);
            if (logId <= 0) throw new InvalidOperationException("Payment log insert did not return an ID.");

            // If an archived booking has no room charge rows left, the latest
            // PaymentsUpdateTB entry is the historical paid baseline.
            var archiveWithoutCharges = false;
            await using (var rows = new SqlCommand(@"
SELECT CASE WHEN EXISTS(SELECT 1 FROM dbo.payments
 WHERE hotel_id=@hotel AND reg_id=@reg) THEN 0 ELSE 1 END;", cn, tx))
            {
                rows.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                rows.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
                archiveWithoutCharges = Convert.ToInt32(await rows.ExecuteScalarAsync(ct) ?? 0, CultureInfo.InvariantCulture) == 1;
            }
            var updated = await UpdatePaymentTotalsAsync(cn, tx, hotelId, regId, ct, method,
                paidAfterArchivePayment: archiveWithoutCharges ? totals.PaidAmount + delta : null,
                requireUpdate: true,
                statusOverride: archiveWithoutCharges ? guest.Status : null);

            await using (var audit = new SqlCommand(@"
INSERT dbo.PaymentAdjustmentAuditTB
(hotel_id,reg_id,correction_type,original_payment_log_id,added_payment_log_id,
 previous_effective_amount,new_effective_amount,delta_amount,effective_payment_date,
 user_id,user_name,ip_address,reason,request_id)
VALUES(@hotel,@reg,@type,@original,@added,@previous,@corrected,@delta,@date,
 @user,@name,@ip,@reason,@requestId);", cn, tx))
            {
                audit.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                audit.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
                audit.Parameters.Add("@type", SqlDbType.VarChar, 24).Value = isAdjustment ? "INCREASE" : "BACKDATED";
                audit.Parameters.Add("@original", SqlDbType.Int).Value = isAdjustment ? (object)originalLogId : DBNull.Value;
                audit.Parameters.Add("@added", SqlDbType.Int).Value = logId;
                var previousParameter = audit.Parameters.Add("@previous", SqlDbType.Decimal);
                previousParameter.Precision = 18; previousParameter.Scale = 2;
                previousParameter.Value = (object?)previousEffectiveAmount ?? DBNull.Value;
                var correctedParameter = audit.Parameters.Add("@corrected", SqlDbType.Decimal);
                correctedParameter.Precision = 18; correctedParameter.Scale = 2;
                correctedParameter.Value = isAdjustment ? (object)newCorrectedTotal : DBNull.Value;
                var deltaParameter = audit.Parameters.Add("@delta", SqlDbType.Decimal);
                deltaParameter.Precision = 18; deltaParameter.Scale = 2;
                deltaParameter.Value = delta;
                audit.Parameters.Add("@date", SqlDbType.Date).Value = selectedDate.Date;
                audit.Parameters.Add("@user", SqlDbType.VarChar, 50).Value = userId;
                audit.Parameters.Add("@name", SqlDbType.NVarChar, 150).Value = userName;
                audit.Parameters.Add("@ip", SqlDbType.VarChar, 64).Value = ip;
                audit.Parameters.Add("@reason", SqlDbType.NVarChar, 500).Value = reason;
                audit.Parameters.Add("@requestId", SqlDbType.UniqueIdentifier).Value = operationId;
                await audit.ExecuteNonQueryAsync(ct);
            }
            await InsertReservationActionLogAsync(cn, tx, hotelId, userId, userName,
                ip, regId, isAdjustment ? "PAYMENT_ADJUSTED" : "PAST_PAYMENT_ADDED",
                $"PaymentLog #{logId}; original #{originalLogId}; {method}; delta {delta:0.00}; " +
                $"effective {selectedDate:dd MMM yyyy hh:mm tt}; recorded {DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC; reason: {reason}", ct);
            await tx.CommitAsync(ct);
            return CheckInOperationResult.Ok(isAdjustment ? "Payment adjustment recorded." : "Past payment recorded.",
                regId, logId, data: new { totals = updated, amountAdded = delta, paymentLogId = logId });
        }
        catch (Exception ex)
        {
            try { await tx.RollbackAsync(ct); } catch { /* transaction may already have rolled back */ }
            _logger.LogError(ex, "Historical payment correction failed for hotel {Hotel} reservation {Reg}", hotelId, regId);
            return CheckInOperationResult.Fail("Payment was not changed. " + ex.Message);
        }
    }

    public async Task<CheckInOperationResult> RefundPaymentAsync(
        string hotelId, string userId, string userName, string ip,
        RefundPaymentRequest request, CancellationToken ct = default)
    {
        if (request == null || request.LogId <= 0 || request.Amount <= 0)
            return CheckInOperationResult.Fail("Enter a valid refund amount.");
        if (string.IsNullOrWhiteSpace(request.RegId))
            return CheckInOperationResult.Fail("Reservation ID is required.");
        if (string.IsNullOrWhiteSpace(request.Reason))
            return CheckInOperationResult.Fail("Refund reason is required.");

        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);

        if (await CorporateLedgerSql.TransferredAsync(cn,null,hotelId,request.RegId,ct)>0)
            return CheckInOperationResult.Fail("Reconcile the company invoice before refunding this folio.");
        var calendarPaymentRights = await CalendarFinancialPermissions.LoadAsync(cn, hotelId, userId, ct);
        if (!calendarPaymentRights.CanRefund)
            return CheckInOperationResult.Fail("You do not have refund permission.");

        // Do all validation/provider work before opening the SQL transaction. This is
        // the same shape as the WebForms refund flow and prevents an external Stripe/
        // Clover call from holding database locks while the card processor responds.
        var original = await GetPaymentLogRowAsync(cn, null, hotelId, request.RegId, request.LogId, ct);
        if (original == null) return CheckInOperationResult.Fail("Payment record not found.");
        if (original.Amount <= 0) return CheckInOperationResult.Fail("This row is not refundable.");

        var already = await GetRefundedAmountAsync(
            cn, null, hotelId, request.RegId,
            original.PaymentId, original.ChargeId, request.LogId, ct);
        var remainingRefundable = Math.Abs(original.Amount) - already;
        if (remainingRefundable <= 0.005m)
            return CheckInOperationResult.Fail("This payment is already fully refunded.");
        if (request.Amount > remainingRefundable + 0.005m)
            return CheckInOperationResult.Fail($"Maximum refundable amount is {remainingRefundable:0.00}.");

        // Keep existing provider refunds intact, but treat a payment with no
        // provider transaction identifiers as a manually recorded PMS payment.
        // This covers Cash, Bank Transfer, Cheque and any other manually selected
        // method without sending a refund request to Stripe/Clover.
        var hasProviderReference =
            !string.IsNullOrWhiteSpace(original.PaymentId) ||
            !string.IsNullOrWhiteSpace(original.ChargeId);

        if (IsCashMethod(original.Method) || !hasProviderReference)
        {
            original.RefundId = IsCashMethod(original.Method)
                ? "CASH_REFUND_" + Guid.NewGuid().ToString("N")
                : "MANUAL_REFUND_" + Guid.NewGuid().ToString("N");
        }
        else if (original.Method.Contains("Clover", StringComparison.OrdinalIgnoreCase))
        {
            var provider = await RefundCloverProviderAsync(cn, hotelId, original, request.Amount, ct);
            if (!provider.Success) return CheckInOperationResult.Fail(provider.Message);
            original.RefundId = provider.PaymentIntentId;
        }
        else
        {
            var provider = await RefundStripeProviderAsync(cn, hotelId, original, request.Amount, ct);
            if (!provider.Success) return CheckInOperationResult.Fail(provider.Message);
            original.RefundId = provider.PaymentIntentId;
        }

        await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        try
        {
            await ReservationChangeAudit.CaptureBeforeAsync(cn, tx, hotelId, request.RegId, ct);
            string arrivalDate = string.Empty;
            string departureDate = string.Empty;
            string guestName = "Refund";
            string status = "check in";
            string visitId = string.Empty;
            decimal grandTotal = 0m;
            decimal roomSecurity = 0m;
            decimal oldPayable = 0m;
            decimal oldPaid = 0m;
            decimal oldRemaining = 0m;

            // WebForms takes its refund ledger snapshot from the latest
            // PaymentsUpdateTB row and then applies the refund as:
            // paid -= refund, remaining += refund, payable += refund.
            await using (var snap = new SqlCommand(@"
SELECT TOP 1
       ISNULL(arrival_date,''),
       ISNULL(departure_date,''),
       ISNULL(name,''),
       ISNULL(TRY_CONVERT(decimal(18,2),NULLIF(LTRIM(RTRIM(grand_total)),'')),0),
       ISNULL(TRY_CONVERT(decimal(18,2),NULLIF(LTRIM(RTRIM(room_security)),'')),0),
       ISNULL(TRY_CONVERT(decimal(18,2),NULLIF(LTRIM(RTRIM(payable)),'')),0),
       ISNULL(TRY_CONVERT(decimal(18,2),NULLIF(LTRIM(RTRIM(paid_amount)),'')),0),
       ISNULL(TRY_CONVERT(decimal(18,2),NULLIF(LTRIM(RTRIM(remaining_amount)),'')),0),
       ISNULL(status,''),
       ISNULL(visit_id,'')
FROM dbo.PaymentsUpdateTB
WHERE reg_id=@reg AND hotel_id=@hotel
ORDER BY currentdate DESC, id DESC;", cn, tx))
            {
                snap.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = request.RegId.Trim();
                snap.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                await using var rd = await snap.ExecuteReaderAsync(ct);
                if (await rd.ReadAsync(ct))
                {
                    arrivalDate = Convert.ToString(rd.GetValue(0), CultureInfo.InvariantCulture) ?? string.Empty;
                    departureDate = Convert.ToString(rd.GetValue(1), CultureInfo.InvariantCulture) ?? string.Empty;
                    guestName = Convert.ToString(rd.GetValue(2), CultureInfo.InvariantCulture)?.Trim() ?? string.Empty;
                    grandTotal = DbDecimal(rd.GetValue(3));
                    roomSecurity = DbDecimal(rd.GetValue(4));
                    oldPayable = DbDecimal(rd.GetValue(5));
                    oldPaid = DbDecimal(rd.GetValue(6));
                    oldRemaining = DbDecimal(rd.GetValue(7));
                    status = Convert.ToString(rd.GetValue(8), CultureInfo.InvariantCulture)?.Trim() ?? "check in";
                    visitId = Convert.ToString(rd.GetValue(9), CultureInfo.InvariantCulture)?.Trim() ?? string.Empty;
                }
            }

            if (string.IsNullOrWhiteSpace(guestName) || string.IsNullOrWhiteSpace(visitId))
            {
                var guest = await GetGuestSummaryAsync(cn, tx, hotelId, request.RegId, ct);
                if (guest != null)
                {
                    if (string.IsNullOrWhiteSpace(guestName)) guestName = guest.Name;
                    if (string.IsNullOrWhiteSpace(arrivalDate)) arrivalDate = guest.Arrival;
                    if (string.IsNullOrWhiteSpace(departureDate)) departureDate = guest.Departure;
                    if (string.IsNullOrWhiteSpace(status)) status = guest.Status;
                    if (string.IsNullOrWhiteSpace(visitId)) visitId = guest.VisitId;
                }
            }
            if (string.IsNullOrWhiteSpace(guestName)) guestName = "Refund";

            var refundAmount = Math.Abs(request.Amount);
            var negativeRefundAmount = -refundAmount;
            var newPaid = oldPaid - refundAmount;
            var newRemaining = oldRemaining + refundAmount;
            var newPayable = oldPayable + refundAmount;

            // The current PMS schema contains the provider/refund metadata used by
            // WebForms. Keep a fallback for installations that still have the older
            // PaymentsLogTB column set.
            var hasRefundMetadata = false;
            await using (var schema = new SqlCommand(@"
SELECT CASE WHEN
       COL_LENGTH('dbo.PaymentsLogTB','PaymentId') IS NOT NULL
   AND COL_LENGTH('dbo.PaymentsLogTB','chargeid') IS NOT NULL
   AND COL_LENGTH('dbo.PaymentsLogTB','RefundId') IS NOT NULL
   AND COL_LENGTH('dbo.PaymentsLogTB','externalrefundid') IS NOT NULL
   AND COL_LENGTH('dbo.PaymentsLogTB','notes') IS NOT NULL
THEN 1 ELSE 0 END;", cn, tx))
            {
                hasRefundMetadata = Convert.ToInt32(await schema.ExecuteScalarAsync(ct) ?? 0, CultureInfo.InvariantCulture) == 1;
            }

            var insert = hasRefundMetadata
                ? @"
INSERT INTO dbo.PaymentsLogTB
(reg_id,arrival_date,departure_date,currentdate,name,grand_total,room_security,payable,paid_amount,remaining_amount,
 payment_method,status,visit_id,user_id,hotel_id,cb_status,systemUser,systemName,ipAddress,PaymentId,chargeid,RefundId,externalrefundid,notes)
VALUES
(@reg,@arrival,@departure,@current,'Refund',@grand,@security,@payable,@paid,@remaining,
 @method,@status,@visit,@user,@hotel,'1',@systemUser,@systemName,@ip,@paymentId,@chargeId,@refundId,@externalRefundId,@notes);"
                : @"
INSERT INTO dbo.PaymentsLogTB
(reg_id,arrival_date,departure_date,currentdate,name,grand_total,room_security,payable,paid_amount,remaining_amount,
 payment_method,status,visit_id,user_id,hotel_id,cb_status,systemUser,systemName,ipAddress)
VALUES
(@reg,@arrival,@departure,@current,'Refund',@grand,@security,@payable,@paid,@remaining,
 @method,@status,@visit,@user,@hotel,'1',@systemUser,@systemName,@ip);";

            await using (var cmd = new SqlCommand(insert, cn, tx))
            {
                cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = request.RegId.Trim();
                cmd.Parameters.Add("@arrival", SqlDbType.VarChar, 50).Value = arrivalDate;
                cmd.Parameters.Add("@departure", SqlDbType.VarChar, 50).Value = departureDate;
                cmd.Parameters.Add("@current", SqlDbType.DateTime).Value = _hotelClock.GetHotelNow(hotelId);
                cmd.Parameters.Add("@grand", SqlDbType.VarChar, 50).Value = grandTotal.ToString(CultureInfo.InvariantCulture);
                cmd.Parameters.Add("@security", SqlDbType.VarChar, 50).Value = roomSecurity.ToString(CultureInfo.InvariantCulture);
                cmd.Parameters.Add("@payable", SqlDbType.VarChar, 50).Value = oldPayable.ToString(CultureInfo.InvariantCulture);
                cmd.Parameters.Add("@paid", SqlDbType.VarChar, 50).Value = negativeRefundAmount.ToString(CultureInfo.InvariantCulture);
                cmd.Parameters.Add("@remaining", SqlDbType.VarChar, 50).Value = oldRemaining.ToString(CultureInfo.InvariantCulture);
                cmd.Parameters.Add("@method", SqlDbType.VarChar, 100).Value = original.Method;
                cmd.Parameters.Add("@status", SqlDbType.VarChar, 50).Value = string.IsNullOrWhiteSpace(status) ? "check in" : status;
                cmd.Parameters.Add("@visit", SqlDbType.VarChar, 50).Value = visitId;
                cmd.Parameters.Add("@user", SqlDbType.VarChar, 50).Value = userId;
                cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                cmd.Parameters.Add("@systemUser", SqlDbType.VarChar, 150).Value = userName;
                cmd.Parameters.Add("@systemName", SqlDbType.VarChar, 150).Value = Environment.MachineName;
                cmd.Parameters.Add("@ip", SqlDbType.VarChar, 64).Value = ip ?? string.Empty;
                if (hasRefundMetadata)
                {
                    cmd.Parameters.Add("@paymentId", SqlDbType.VarChar, 200).Value = original.PaymentId ?? string.Empty;
                    cmd.Parameters.Add("@chargeId", SqlDbType.VarChar, 200).Value = original.ChargeId ?? string.Empty;
                    cmd.Parameters.Add("@refundId", SqlDbType.VarChar, 200).Value = original.RefundId ?? string.Empty;
                    // Link the refund row to the exact original payment log. This is
                    // additional compatibility for cash rows that have no provider ID.
                    cmd.Parameters.Add("@externalRefundId", SqlDbType.VarChar, 200).Value = request.LogId.ToString(CultureInfo.InvariantCulture);
                    cmd.Parameters.Add("@notes", SqlDbType.VarChar, -1).Value = request.Reason.Trim();
                }
                await cmd.ExecuteNonQueryAsync(ct);
            }

            await using (var upd = new SqlCommand(@"
UPDATE dbo.PaymentsUpdateTB
SET paid_amount=@paid,
    remaining_amount=@remaining,
    payable=@payable,
    currentdate=@now
WHERE reg_id=@reg AND hotel_id=@hotel;", cn, tx))
            {
                upd.Parameters.Add("@paid", SqlDbType.VarChar, 50).Value = newPaid.ToString(CultureInfo.InvariantCulture);
                upd.Parameters.Add("@remaining", SqlDbType.VarChar, 50).Value = newRemaining.ToString(CultureInfo.InvariantCulture);
                upd.Parameters.Add("@payable", SqlDbType.VarChar, 50).Value = newPayable.ToString(CultureInfo.InvariantCulture);
                upd.Parameters.Add("@now", SqlDbType.DateTime).Value = _hotelClock.GetHotelNow(hotelId);
                upd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = request.RegId.Trim();
                upd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                await upd.ExecuteNonQueryAsync(ct);
            }

            await InsertReservationActionLogAsync(
                cn, tx, hotelId, userId, userName, ip, request.RegId,
                "REFUND",
                $"Refunded: {refundAmount:0.00}", ct);

            await tx.CommitAsync(ct);
            return CheckInOperationResult.Ok("Refund processed successfully.", request.RegId);
        }
        catch (Exception ex)
        {
            try { await tx.RollbackAsync(ct); } catch { }
            _logger.LogError(ex, "Refund failed for {RegId}.", request.RegId);
            return CheckInOperationResult.Fail("Unable to refund payment. " + ex.Message);
        }
    }

    public async Task<CheckInOperationResult> SaveGuestAndCheckInAsync(
        string hotelId, string userId, string userName, string ip,
        SaveCheckInRequest request, CancellationToken ct = default)
    {
        if (CorporateLedgerSql.IsCompanyCredit(request?.PaymentMethod)) return CheckInOperationResult.Fail("Bill to Company is available only at final checkout.");
        var g = request?.Guest ?? new GuestCheckInInput();
        if (string.IsNullOrWhiteSpace(g.RegId)) return CheckInOperationResult.Fail("Save or load the guest first.");
        if (ContainsParentheses(g.Phone)) return CheckInOperationResult.Fail("Phone number cannot contain parentheses.");

        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        var status = await GetReservationStatusAsync(cn, null, hotelId, g.RegId, ct);
        if (IsCheckedOut(status)) return CheckInOperationResult.Fail("This guest is already checked out.");

        // A booking can already be checked in while a newly-added room remains
        // in Reservation status. Check-in is therefore decided by room rows,
        // not only by the master guest status.
        var alreadyCheckedIn = IsCheckIn(status);
        var roomRows = await GetRoomRowsAsync(cn, null, hotelId, g.RegId, ct);
        var requestedIds = new HashSet<int>(request.SelectedChargeIds ?? new List<int>());
        var requestedRooms = new HashSet<string>((request.SelectedRoomNos ?? new List<string>()).Where(x => !string.IsNullOrWhiteSpace(x)), StringComparer.OrdinalIgnoreCase);

        List<CheckInChargeRow> selectedRows;
        if (requestedIds.Count > 0)
        {
            selectedRows = roomRows.Where(x => requestedIds.Contains(x.Id) && IsReservation(x.ReservationStatus)).ToList();
            if (selectedRows.Count != requestedIds.Count)
                return CheckInOperationResult.Fail("One or more selected rooms are no longer in Reservation status. Please select the pending room again.");
        }
        else
        {
            selectedRows = roomRows.Where(x => requestedRooms.Contains(x.RoomNo) && IsReservation(x.ReservationStatus)).ToList();
        }

        if (selectedRows.Count == 0)
            return CheckInOperationResult.Fail("Select at least one pending Room Rent row to check in.");

        var selectedRooms = new HashSet<string>(selectedRows.Select(x => x.RoomNo).Where(x => !string.IsNullOrWhiteSpace(x)), StringComparer.OrdinalIgnoreCase);

        await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        try
        {
            if (!await CorporateLedgerSql.ValidSelectionAsync(cn, tx, hotelId, g.RegId, g.Company, ct))
                return CheckInOperationResult.Fail("Select an active company for this hotel.");
            await ReservationChangeAudit.CaptureBeforeAsync(cn, tx, hotelId, g.RegId, ct);
            // A NewReservationsTB row may reach this endpoint directly. Preserve the WebForms snapshot copy first.
            if (!await GuestLogExistsAsync(cn, tx, hotelId, g.RegId, ct))
            {
                var visit = g.VisitId.Length > 0 ? g.VisitId : await GetNextVisitIdAsync(cn, tx, hotelId, ct);
                var customNo = await UpsertGuestMasterAsync(cn, tx, hotelId, userId, userName, ip, g.RegId, visit, g, ct);
                await CopyOrInsertGuestLogAsync(cn, tx, hotelId, userId, userName, ip, g.RegId, visit, customNo, g, ct);
                g.VisitId = visit;
            }

            var complementary = request.PaymentMethod.Equals("Complementary", StringComparison.OrdinalIgnoreCase);
            var hotelNow = _hotelClock.GetHotelNow(hotelId);
            var arrivalTime = hotelNow.ToString("hh:mm tt", CultureInfo.InvariantCulture);
            const string updateGuest = @"
UPDATE dbo.GuestInformationLogTB
SET res_status='check in', Complementary=@complementary, ArrivalTime=@arrivalTime, DepartureTime='12:00 PM',
    -- Direct check-in must persist the supplied VAT/NTN and company even
    -- when the guest log was created earlier (not only in the INSERT path).
    vatno=COALESCE(NULLIF(LTRIM(RTRIM(@vatno)),''),vatno),
    Status=COALESCE(NULLIF(LTRIM(RTRIM(@company)),''),Status)
WHERE hotel_id=@hotel AND reg_id=@reg;";
            await using (var cmd = new SqlCommand(updateGuest, cn, tx))
            {
                cmd.Parameters.Add("@complementary", SqlDbType.VarChar, 10).Value = complementary ? "Yes" : "No";
                cmd.Parameters.Add("@vatno", SqlDbType.VarChar, 30).Value = (g.VatNo ?? string.Empty).Trim();
                cmd.Parameters.Add("@company", SqlDbType.VarChar, 180).Value = (g.Company ?? string.Empty).Trim();
                cmd.Parameters.Add("@arrivalTime", SqlDbType.VarChar, 20).Value = arrivalTime;
                cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = g.RegId;
                await cmd.ExecuteNonQueryAsync(ct);
            }

            if (complementary && !alreadyCheckedIn)
            {
                await using var cmd = new SqlCommand(@"
UPDATE dbo.payments
SET res_status='check in', ArrivalTime=@arrivalTime, DepartureTime='12:00 PM', Rate='0',Charge='0',GST='0',Bed='0',totalamount='0'
WHERE hotel_id=@hotel AND reg_id=@reg;", cn, tx);
                cmd.Parameters.Add("@arrivalTime", SqlDbType.VarChar, 20).Value = arrivalTime;
                cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = g.RegId;
                await cmd.ExecuteNonQueryAsync(ct);
            }
            else
            {
                foreach (var selectedRow in selectedRows)
                {
                    await using var cmd = new SqlCommand(@"
UPDATE dbo.payments
SET res_status='check in', ArrivalTime=@arrivalTime, DepartureTime='12:00 PM'
WHERE ID=@id AND hotel_id=@hotel AND reg_id=@reg
  AND LTRIM(RTRIM(ISNULL(descr,'')))='Room Rent'
  AND LOWER(LTRIM(RTRIM(ISNULL(res_status,''))))='reservation';", cn, tx);
                    cmd.Parameters.Add("@arrivalTime", SqlDbType.VarChar, 20).Value = arrivalTime;
                    cmd.Parameters.Add("@id", SqlDbType.Int).Value = selectedRow.Id;
                    cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                    cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = g.RegId;
                    var affected = await cmd.ExecuteNonQueryAsync(ct);
                    if (affected != 1)
                        throw new InvalidOperationException($"Room {selectedRow.RoomNo} changed status before check-in completed.");

                    if (!string.IsNullOrWhiteSpace(selectedRow.RoomNo))
                    {
                        await using var roomCmd = new SqlCommand("UPDATE dbo.RoomsTB SET room_status='Occupied' WHERE Hotel_id=@hotel AND room_no=@room", cn, tx);
                        roomCmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                        roomCmd.Parameters.Add("@room", SqlDbType.VarChar, 50).Value = selectedRow.RoomNo;
                        await roomCmd.ExecuteNonQueryAsync(ct);
                    }
                }
            }

            // Non-room service rows follow the booking status when at least one room checks in, just as the legacy page's totals/status flow does.
            await using (var cmd = new SqlCommand(@"
UPDATE dbo.payments SET res_status='check in'
WHERE hotel_id=@hotel AND reg_id=@reg AND res_status='reservation' AND ISNULL(descr,'')<>'Room Rent';
UPDATE dbo.PaymentsLogTB SET status='check in'
WHERE hotel_id=@hotel AND reg_id=@reg AND status='reservation';
UPDATE dbo.PaymentsUpdateTB SET status='check in', arrival_date=@arrival, departure_date=@departure, name=@name
WHERE hotel_id=@hotel AND reg_id=@reg AND status='reservation';", cn, tx))
            {
                cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = g.RegId;
                cmd.Parameters.Add("@arrival", SqlDbType.VarChar, 50).Value = FmtLegacyDate(g.ArrivalDate);
                cmd.Parameters.Add("@departure", SqlDbType.VarChar, 50).Value = FmtLegacyDate(g.DepartureDate);
                cmd.Parameters.Add("@name", SqlDbType.VarChar, 250).Value = (g.FirstName + " " + g.LastName).Trim();
                await cmd.ExecuteNonQueryAsync(ct);
            }

            var visitId = g.VisitId.Length > 0 ? g.VisitId : await GetVisitIdAsync(cn, tx, hotelId, g.RegId, ct);
            await using (var invoice = new SqlCommand(@"
IF NOT EXISTS (SELECT 1 FROM dbo.InvoiceNoTB WHERE hotel_id=@hotel AND reg_id=@reg AND visit_id=@visit)
INSERT INTO dbo.InvoiceNoTB(reg_id,visit_id,arrival,departure,status,hotel_id,systemUser,systemName,ipAddress)
VALUES(@reg,@visit,@arrival,@departure,'1',@hotel,@systemUser,@systemName,@ip);", cn, tx))
            {
                invoice.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = g.RegId;
                invoice.Parameters.Add("@visit", SqlDbType.VarChar, 50).Value = visitId;
                invoice.Parameters.Add("@arrival", SqlDbType.VarChar, 50).Value = FmtLegacyDate(g.ArrivalDate);
                invoice.Parameters.Add("@departure", SqlDbType.VarChar, 50).Value = FmtLegacyDate(g.DepartureDate);
                invoice.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                invoice.Parameters.Add("@systemUser", SqlDbType.VarChar, 150).Value = userName;
                invoice.Parameters.Add("@systemName", SqlDbType.VarChar, 150).Value = Environment.MachineName;
                invoice.Parameters.Add("@ip", SqlDbType.VarChar, 64).Value = ip;
                await invoice.ExecuteNonQueryAsync(ct);
            }

            await PreserveBookingIdAndDeleteReservationAsync(cn, tx, hotelId, g.RegId, ct);

            if (request.PaidAmount > 0 || request.RoomSecurity > 0 || complementary)
            {
                var payReq = new RecordCheckInPaymentRequest
                {
                    RegId = g.RegId, VisitId = visitId,
                    Amount = request.PaidAmount, RoomSecurity = request.RoomSecurity,
                    Method = request.PaymentMethod, Note = request.SecurityNote
                };
                var totals = await LoadTotalsAsync(cn, tx, hotelId, g.RegId, await IsRoundTotalAsync(cn, tx, hotelId, ct), ct);
                var guestSummary = await GetGuestSummaryAsync(cn, tx, hotelId, g.RegId, ct);
                var amount = complementary ? totals.GrandTotal : request.PaidAmount;
                if (amount > 0)
                    await InsertPaymentLogInternalAsync(cn, tx, hotelId, userId, userName, ip, payReq, guestSummary!, totals,
                        amount, complementary ? 0m : totals.GrandTotal, totals.PaidAmount + amount, totals.GrandTotal - totals.PaidAmount - amount, ct);
                if (request.RoomSecurity > 0)
                    await InsertSecurityMovementInternalAsync(cn, tx, hotelId, userId, userName, ip,
                        new SecurityMovementRequest { RegId = g.RegId, VisitId = visitId, Amount = request.RoomSecurity, Method = request.PaymentMethod, Note = request.SecurityNote, Movement = "deposit" }, ct);
            }

            await UpdatePaymentTotalsAsync(cn, tx, hotelId, g.RegId, ct, request.PaymentMethod);
            await InsertReservationActionLogAsync(cn, tx, hotelId, userId, userName, ip, g.RegId,
                alreadyCheckedIn ? "CHECK IN ADDED ROOM" : "CHECK IN",
                "Rooms: " + string.Join(", ", selectedRooms), ct);
            await tx.CommitAsync(ct);

            // WebForms parity: notify the guest only after a successful check-in.
            // SMTP failures are logged separately and must never undo the check-in.
            var welcomeEmailStatus = await _stayEmail.SendWelcomeOnceAsync(hotelId, g.RegId, selectedRooms.ToArray());

            var redirect = request.SaveAndPrint || request.PostAndPrint
                ? BuildInvoiceUrl(g.RegId, visitId, hotelId, userId, userName, request.PaymentMethod, "CHECK-IN", request.RoomSecurity, request.PaidAmount)
                : string.Empty;
            return CheckInOperationResult.Ok(alreadyCheckedIn ? "Selected room checked in successfully." : "Check in successful.", g.RegId, redirectUrl: redirect,
                data: new { rooms = selectedRooms.ToArray(), paymentIds = selectedRows.Select(x => x.Id).ToArray(), visitId, partial = alreadyCheckedIn,
                    welcomeEmailStatus });
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync(ct);
            _logger.LogError(ex, "CheckIn failed for {RegId}.", g.RegId);
            return CheckInOperationResult.Fail("Unable to complete check-in. " + ex.Message);
        }
    }

    public async Task<CheckInOperationResult> UndoCheckInAsync(
        string hotelId, string userId, string userName, string ip, string regId, int paymentId = 0, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(regId)) return CheckInOperationResult.Fail("Reservation ID is required.");
        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(ct);
        try
        {
            await ReservationChangeAudit.CaptureBeforeAsync(cn, tx, hotelId, regId, ct);
            // One reservation may contain multiple Room Rent rows. Never update all by reg_id.
            var checkedInIds = new List<int>();
            await using (var rows = new SqlCommand(@"
SELECT ID FROM dbo.payments WITH (UPDLOCK, HOLDLOCK)
WHERE hotel_id=@hotel AND reg_id=@reg AND LTRIM(RTRIM(ISNULL(descr,'')))='Room Rent'
  AND LOWER(LTRIM(RTRIM(ISNULL(res_status,'')))) IN ('check in','checked in','checkin');", cn, tx))
            {
                rows.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                rows.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
                await using var reader = await rows.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct)) checkedInIds.Add(reader.GetInt32(0));
            }
            if (checkedInIds.Count == 0)
                return CheckInOperationResult.Fail("No checked-in room was found for this reservation.");
            if (paymentId <= 0 && checkedInIds.Count != 1)
                return CheckInOperationResult.Fail("Select the individual room to undo from the Front Desk Calendar.");
            var targetId = paymentId > 0 ? paymentId : checkedInIds[0];
            if (!checkedInIds.Contains(targetId))
                return CheckInOperationResult.Fail("Selected room is no longer checked in.");

            await using (var cmd = new SqlCommand(@"
UPDATE dbo.payments SET res_status='reservation'
WHERE hotel_id=@hotel AND reg_id=@reg AND ID=@paymentId
  AND LTRIM(RTRIM(ISNULL(descr,'')))='Room Rent'
  AND LOWER(LTRIM(RTRIM(ISNULL(res_status,'')))) IN ('check in','checked in','checkin');", cn, tx))
            {
                cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
                cmd.Parameters.Add("@paymentId", SqlDbType.Int).Value = targetId;
                if (await cmd.ExecuteNonQueryAsync(ct) != 1)
                    return CheckInOperationResult.Fail("Selected room status changed. Refresh the calendar and retry.");
            }

            // The shared guest header remains checked in while ANY other room stays checked in.
            if (checkedInIds.Count == 1)
            {
                await using var header = new SqlCommand(@"
UPDATE dbo.GuestInformationLogTB SET res_status='reservation'
WHERE hotel_id=@hotel AND reg_id=@reg
  AND LOWER(LTRIM(RTRIM(ISNULL(res_status,'')))) IN ('check in','checked in','checkin');", cn, tx);
                header.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                header.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
                await header.ExecuteNonQueryAsync(ct);
            }
            await InsertReservationActionLogAsync(cn, tx, hotelId, userId, userName, ip, regId,
                "UNDO CHECK IN", "Check-in reversed for one room; other rooms unaffected.", ct);
            await tx.CommitAsync(ct);
            return CheckInOperationResult.Ok("Selected room check-in has been undone.", regId,
                data: new { paymentId = targetId, remainingCheckedInRooms = checkedInIds.Count - 1 });
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync(ct);
            _logger.LogError(ex, "Room undo check-in failed for {RegId} / {PaymentId}.", regId, paymentId);
            return CheckInOperationResult.Fail("Unable to undo selected room check-in. " + ex.Message);
        }
    }

    // Undo CHECKOUT is a separate privileged operation from undo CHECK-IN. Only
    // exact checked-out room payment IDs selected by the user can be reversed.
    public async Task<IReadOnlyList<CheckoutRoomOption>> GetUndoCheckoutRoomsAsync(
        string hotelId, string userId, string regId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(regId)) return Array.Empty<CheckoutRoomOption>();
        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        var perm = await LoadPermissionsCoreAsync(cn, hotelId, userId, ct);
        if (!perm.HasExplicitAction("Undo Checkout")) return Array.Empty<CheckoutRoomOption>();
        return await LoadUndoCheckoutRoomsAsync(cn, null, hotelId, regId, ct);
    }

    private static async Task<List<CheckoutRoomOption>> LoadUndoCheckoutRoomsAsync(
        SqlConnection cn, SqlTransaction? tx, string hotelId, string regId, CancellationToken ct)
    {
        var rows = new List<CheckoutRoomOption>();
        await using var cmd = new SqlCommand(@"
SELECT p.ID,p.room_no,p.[Type],p.guestname,p.ArrivalDate,p.DepartureDate
FROM dbo.payments p WITH (UPDLOCK, HOLDLOCK)
WHERE p.hotel_id=@hotel AND p.reg_id=@reg AND LTRIM(RTRIM(ISNULL(p.descr,'')))='Room Rent'
  AND LOWER(REPLACE(REPLACE(LTRIM(RTRIM(ISNULL(p.res_status,''))),' ',''),'-','')) IN ('checkout','checkedout')
ORDER BY p.ID;", cn, tx);
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId.Trim();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) rows.Add(new CheckoutRoomOption
        {
            PaymentId = I(reader, "ID"), RoomNo = S(reader, "room_no"),
            Category = S(reader, "Type"), GuestName = S(reader, "guestname"),
            Arrival = DateAny(reader, "ArrivalDate"), Departure = DateAny(reader, "DepartureDate")
        });
        return rows;
    }

    public async Task<CheckInOperationResult> UndoCheckoutAsync(
        string hotelId, string userId, string userName, string ip, UndoCheckoutRequest request,
        CancellationToken ct = default)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.RegId) || request.PaymentIds == null)
            return CheckInOperationResult.Fail("Select a reservation and rooms to undo checkout.");
        var ids = request.PaymentIds.Distinct().ToArray();
        if (ids.Length == 0 || ids.Any(id => id <= 0))
            return CheckInOperationResult.Fail("Select at least one checked-out room.");
        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        // Permission must be present AND allowed. Never use legacy default-allow.
        var p = await LoadPermissionsCoreAsync(cn, hotelId, userId, ct);
        if (!p.HasExplicitAction("Undo Checkout"))
            return CheckInOperationResult.Fail("Undo Checkout permission is required.");
        await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        try
        {
            if (await CorporateLedgerSql.TransferredAsync(cn,tx,hotelId,request.RegId,ct)>0)
                return CheckInOperationResult.Fail("This checkout has a company invoice. Reconcile it before undoing checkout.");
            await ReservationChangeAudit.CaptureBeforeAsync(cn, tx, hotelId, request.RegId, ct);
            if (await HasIssuedFiscalInvoiceForChargeAsync(cn, tx, hotelId, request.RegId, ct))
                return CheckInOperationResult.Fail("An FBR/PRA invoice has been issued. Reconcile the fiscal invoice before undoing checkout.");
            var available = await LoadUndoCheckoutRoomsAsync(cn, tx, hotelId, request.RegId, ct);
            var selected = available.Where(x => ids.Contains(x.PaymentId)).ToArray();
            if (selected.Length != ids.Length)
                return CheckInOperationResult.Fail("Room checkout status changed. Refresh the reservation and select again.");

            // Undoing a historical stay must not be blocked merely because the
            // same physical room was checked in for a *later* guest. Lock all
            // other checked-in Room Rent rows and compare stay nights, treating
            // DepartureDate as the exclusive end of the occupied interval.
            // Keep this check in the same SERIALIZABLE transaction as the update.
            foreach (var room in selected)
            {
                if (string.IsNullOrWhiteSpace(room.RoomNo))
                    return CheckInOperationResult.Fail("The selected room has no room number. Reconcile its assignment first.");
                if (!room.Arrival.HasValue || !room.Departure.HasValue ||
                    room.Departure.Value.Date <= room.Arrival.Value.Date)
                    return CheckInOperationResult.Fail("Room " + room.RoomNo + " has missing or invalid stay dates. Reconcile them before undoing checkout.");

                await using var overlap = new SqlCommand(@"
SELECT ArrivalDate, DepartureDate
FROM dbo.payments WITH (UPDLOCK, HOLDLOCK)
WHERE hotel_id=@hotel AND LTRIM(RTRIM(ISNULL(room_no,'')))=@room
  AND reg_id<>@reg AND LTRIM(RTRIM(ISNULL(descr,'')))='Room Rent'
  AND LOWER(REPLACE(REPLACE(LTRIM(RTRIM(ISNULL(res_status,''))),' ',''),'-','')) IN ('checkin','checkedin');", cn, tx);
                overlap.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                overlap.Parameters.Add("@room", SqlDbType.VarChar, 50).Value = room.RoomNo;
                overlap.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = request.RegId;

                await using var overlappingStays = await overlap.ExecuteReaderAsync(ct);
                while (await overlappingStays.ReadAsync(ct))
                {
                    // Legacy Room Rent dates can be SQL dates or strings in
                    // several formats. Use the existing date parser consistently.
                    var otherArrival = DateAny(overlappingStays, "ArrivalDate");
                    var otherDeparture = DateAny(overlappingStays, "DepartureDate");
                    if (!otherArrival.HasValue || !otherDeparture.HasValue ||
                        otherDeparture.Value.Date <= otherArrival.Value.Date)
                        return CheckInOperationResult.Fail("Room " + room.RoomNo +
                            " has another checked-in stay with invalid dates. Reconcile that stay before undoing checkout.");

                    // [arrival, departure) means a guest departing on the 2nd
                    // does not conflict with a new guest arriving on the 2nd.
                    if (room.Arrival.Value.Date < otherDeparture.Value.Date &&
                        otherArrival.Value.Date < room.Departure.Value.Date)
                        return CheckInOperationResult.Fail("Room " + room.RoomNo +
                            " has another checked-in guest during the selected stay dates. Undo checkout cannot proceed.");
                }
            }
            foreach (var room in selected)
            {
                await using var change = new SqlCommand(@"
UPDATE dbo.payments
SET res_status='check in', actual_checkout_date=NULL
WHERE hotel_id=@hotel AND reg_id=@reg AND ID=@id
  AND LTRIM(RTRIM(ISNULL(descr,'')))='Room Rent'
  AND LOWER(REPLACE(REPLACE(LTRIM(RTRIM(ISNULL(res_status,''))),' ',''),'-','')) IN ('checkout','checkedout');", cn, tx);
                change.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                change.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = request.RegId;
                change.Parameters.Add("@id", SqlDbType.Int).Value = room.PaymentId;
                if (await change.ExecuteNonQueryAsync(ct) != 1)
                    throw new InvalidOperationException("Selected room was changed by another user. No undo was saved.");
                // RoomsTB represents CURRENT physical occupancy. Reversing a
                // past/future checkout must not make the room occupied today or
                // overwrite the live status of another non-overlapping guest.
                var hotelToday = _hotelClock.GetHotelToday(hotelId).Date;
                if (room.Arrival!.Value.Date <= hotelToday && hotelToday < room.Departure!.Value.Date)
                {
                    await using var occupancy = new SqlCommand(@"
UPDATE dbo.RoomsTB SET room_status='Occupied'
WHERE Hotel_id=@hotel AND room_no=@room;", cn, tx);
                    occupancy.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                    occupancy.Parameters.Add("@room", SqlDbType.VarChar, 50).Value = room.RoomNo;
                    await occupancy.ExecuteNonQueryAsync(ct);
                }
            }
            // A partial reversal still makes this reservation checked in. Ledger
            // entries remain untouched: refunds and charges are NOT created.
            await using (var header = new SqlCommand(@"
UPDATE dbo.GuestInformationLogTB SET res_status='check in' WHERE hotel_id=@hotel AND reg_id=@reg
  AND LOWER(REPLACE(REPLACE(LTRIM(RTRIM(ISNULL(res_status,''))),' ',''),'-','')) IN ('checkout','checkedout');
UPDATE dbo.PaymentsLogTB SET status='check in' WHERE hotel_id=@hotel AND reg_id=@reg
  AND LOWER(REPLACE(REPLACE(LTRIM(RTRIM(ISNULL(status,''))),' ',''),'-','')) IN ('checkout','checkedout');
UPDATE dbo.PaymentsUpdateTB SET status='check in' WHERE hotel_id=@hotel AND reg_id=@reg
  AND LOWER(REPLACE(REPLACE(LTRIM(RTRIM(ISNULL(status,''))),' ',''),'-','')) IN ('checkout','checkedout');
UPDATE dbo.LaundryTB SET customerstatus='check in' WHERE hotel_id=@hotel AND reg_id=@reg
  AND LOWER(REPLACE(REPLACE(LTRIM(RTRIM(ISNULL(customerstatus,''))),' ',''),'-','')) IN ('checkout','checkedout');", cn, tx))
            {
                header.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                header.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = request.RegId;
                await header.ExecuteNonQueryAsync(ct);
            }
            await InsertReservationActionLogAsync(cn, tx, hotelId, userId, userName, ip, request.RegId,
                "UNDO CHECKOUT", "Reopened Room Rent payment ID(s): " + string.Join(",", ids), ct);
            await tx.CommitAsync(ct);
            foreach (var room in selected)
            {
                try
                {
                    var cat = await GetCategoryIdAsync(hotelId, room.Category, ct);
                    QueueAvailability(hotelId, string.Empty, userId, userName, ip,
                        room.Arrival ?? _hotelClock.GetHotelToday(hotelId),
                        room.Departure ?? _hotelClock.GetHotelToday(hotelId), cat);
                }
                catch (Exception ex) { _logger.LogWarning(ex, "Undo Checkout availability sync failed for {RegId}", request.RegId); }
            }
            return CheckInOperationResult.Ok("Selected room checkout reversed; reservation returned to checked-in status.", request.RegId);
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync(ct);
            _logger.LogError(ex, "Undo checkout failed for {RegId}", request.RegId);
            return CheckInOperationResult.Fail("Unable to undo checkout: " + ex.Message);
        }
    }

    // Only active Room Rent rows belong in checkout confirmation. A departure-date filter
    // would hide early checkouts and guests departing on the same day they checked in.
    public async Task<IReadOnlyList<CheckoutRoomOption>> GetCheckoutRoomsAsync(
        string hotelId, string regId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(hotelId) || string.IsNullOrWhiteSpace(regId))
            return Array.Empty<CheckoutRoomOption>();
        var result = new List<CheckoutRoomOption>();
        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        await using var cmd = new SqlCommand(@"
SELECT p.ID,ISNULL(p.room_no,'') AS room_no,ISNULL(p.[Type],'') AS category,
       ISNULL(NULLIF(LTRIM(RTRIM(p.guestname)),''),
           LTRIM(RTRIM(CONCAT(ISNULL(g.GuestName,''),' ',ISNULL(g.LastName,''))))) AS guest_name,
       p.ArrivalDate,p.DepartureDate
FROM dbo.payments p
OUTER APPLY (SELECT TOP (1) GuestName,LastName FROM dbo.GuestInformationLogTB
             WHERE hotel_id=p.hotel_id AND reg_id=p.reg_id ORDER BY ID DESC) g
WHERE p.hotel_id=@hotel AND p.reg_id=@reg
  AND LTRIM(RTRIM(ISNULL(p.descr,'')))='Room Rent'
  AND LOWER(LTRIM(RTRIM(ISNULL(p.res_status,'')))) IN ('check in','checked in','checkin')
ORDER BY TRY_CONVERT(int,p.room_no),p.room_no,p.ID;",cn);
        cmd.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotelId;
        cmd.Parameters.Add("@reg",SqlDbType.VarChar,100).Value=regId.Trim();
        await using var rd=await cmd.ExecuteReaderAsync(ct);
        while(await rd.ReadAsync(ct)) result.Add(new CheckoutRoomOption
        {
            PaymentId=I(rd,"ID"),RoomNo=S(rd,"room_no"),Category=S(rd,"category"),
            GuestName=S(rd,"guest_name"),Arrival=DateAny(rd,"ArrivalDate"),
            Departure=DateAny(rd,"DepartureDate")
        });
        return result;
    }

    public async Task<object> GetCompanyCreditAsync(string hotelId,string regId,CancellationToken ct)
    {
        await using var cn=new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        await using var tx=(SqlTransaction)await cn.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
        var name=await CorporateLedgerSql.SavedCompanyAsync(cn,tx,hotelId,regId,ct);
        var company=await CorporateLedgerSql.FindCompanyAsync(cn,tx,hotelId,name,ct);
        var remaining=await GetLatestPaymentUpdateRemainingAsync(cn,tx,hotelId,regId,ct)
            ?? (await LoadTotalsAsync(cn,tx,hotelId,regId,false,ct)).Remaining;
        var hotelDate=_hotelClock.GetHotelNow(hotelId).Date;
        remaining=Math.Round(remaining,2);
        // Match the final-checkout guard: all remaining rooms must be checked in.
        // A still-reserved room makes this a partial checkout, even when all in-house rooms are selected.
        var finalPossible=true;
        if(company?.CreditAllowedOn(hotelDate)==true && remaining>0)
        {
            await using var pending=new SqlCommand(@"SELECT TOP(1) 1 FROM dbo.payments
WHERE hotel_id=@hotel AND reg_id=@reg AND descr='Room Rent'
  AND LOWER(LTRIM(RTRIM(ISNULL(res_status,'')))) NOT IN
      ('check out','checkout','checked out','check in','checked in','checkin');",cn,tx);
            pending.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotelId;
            pending.Parameters.Add("@reg",SqlDbType.VarChar,50).Value=regId;
            finalPossible=await pending.ExecuteScalarAsync(ct)==null;
        }
        var eligible=company?.CreditAllowedOn(hotelDate)==true && remaining>0 && finalPossible
            && await CorporateLedgerSql.TransferredAsync(cn,tx,hotelId,regId,ct)==0;
        await tx.CommitAsync(ct);
        var fiscalEnabled=eligible && await FiscalIntegrationService.HasAnyEnabledIntegrationAsync(cn,hotelId,ct);
        return new { eligible=eligible && !fiscalEnabled, company=name, remaining, reason=fiscalEnabled?"Company credit requires fiscal payment-mode setup for this property.":!finalPossible?"Bill to Company is available only at final checkout.":(company?.CreditBlockReason(hotelDate)??"") };
    }

    public async Task<CheckInOperationResult> CheckOutAsync(
        string hotelId, string userId, string userName, string ip, CheckOutRequest request, CancellationToken ct = default)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.RegId)) return CheckInOperationResult.Fail("Guest is no longer checked in.");
        var hotelNow = _hotelClock.GetHotelNow(hotelId);
        var hotelToday = hotelNow.Date;

        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        // Individual room payment rows are authoritative; the master guest status
        // represents the entire reservation and must not block a partial checkout.

        var permissions = await LoadPermissionsAsync(cn, hotelId, userId, ct);
        var fbrEnabled = await FiscalIntegrationService.HasAnyEnabledIntegrationAsync(cn, hotelId, ct);

        // Normal checkout reuses the last payment method already recorded for the guest.
        // The user should not have to select a payment method again just to check out.
        var billCompany = CorporateLedgerSql.IsCompanyCredit(request.PaymentMethod);
        if (billCompany && fbrEnabled) return CheckInOperationResult.Fail("Company credit requires a verified fiscal payment-mode mapping for this property.");
        long? companyInvoiceId = null;
        var effectivePaymentMethod = (request.PaymentMethod ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(effectivePaymentMethod))
        {
            await using var methodCmd = new SqlCommand(@"
SELECT TOP (1) payment_method
FROM
(
    SELECT payment_method,currentdate,1 AS source_order,id
    FROM dbo.PaymentsUpdateTB
    WHERE hotel_id=@hotel AND reg_id=@reg
      AND NULLIF(LTRIM(RTRIM(ISNULL(payment_method,''))),'') IS NOT NULL

    UNION ALL

    SELECT payment_method,currentdate,2 AS source_order,id
    FROM dbo.PaymentsLogTB
    WHERE hotel_id=@hotel AND reg_id=@reg
      AND NULLIF(LTRIM(RTRIM(ISNULL(payment_method,''))),'') IS NOT NULL
) x
ORDER BY currentdate DESC, source_order, id DESC;", cn);
            methodCmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            methodCmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = request.RegId;
            effectivePaymentMethod = Convert.ToString(await methodCmd.ExecuteScalarAsync(ct))?.Trim() ?? string.Empty;
        }

        if (!billCompany && CorporateLedgerSql.IsCompanyCredit(effectivePaymentMethod)) effectivePaymentMethod = string.Empty;
        if (!request.Force || billCompany)
        {
            if (await ScalarIntAsync(cn, null, @"SELECT COUNT(1) FROM dbo.POSstockout WHERE regid=@reg AND hotel_id=@hotel AND bill_status='1'", hotelId, request.RegId, ct) > 0)
                return CheckInOperationResult.Fail("Restaurant Payments are Remaining.");
            if (await ScalarIntAsync(cn, null, @"SELECT COUNT(1) FROM dbo.LaundryTB WHERE reg_id=@reg AND hotel_id=@hotel AND status='1'", hotelId, request.RegId, ct) > 0)
                return CheckInOperationResult.Fail("Laundry Payments are Remaining.");
            var securityBalance = await GetRoomSecurityBalanceAsync(cn, null, hotelId, request.RegId, ct);
            if (Math.Round(securityBalance, 2) != 0m)
                return CheckInOperationResult.Fail("Room Security is not refunded/settled.");
        }

        var rooms = new List<CheckInChargeRow>();
        const string roomsSql = @"
SELECT id,room_no,[Type],DepartureDate,ArrivalDate,res_status,descr
FROM dbo.payments
WHERE reg_id=@reg AND hotel_id=@hotel AND LTRIM(RTRIM(ISNULL(descr,'')))='Room Rent'
  AND LOWER(LTRIM(RTRIM(ISNULL(res_status,'')))) IN ('check in','checked in','checkin')
ORDER BY id;";
        await using (var cmd = new SqlCommand(roomsSql, cn))
        {
            cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = request.RegId;
            cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            while (await rd.ReadAsync(ct))
                rooms.Add(new CheckInChargeRow
                {
                    Id = I(rd, "id"), RoomNo = S(rd, "room_no"), Category = S(rd, "Type"),
                    DepartureDate = DateAny(rd, "DepartureDate"), ArrivalDate = DateAny(rd, "ArrivalDate"),
                    ReservationStatus = S(rd, "res_status"), Description = S(rd, "descr")
                });
        }
        if (rooms.Count == 0) return CheckInOperationResult.Fail("No checked-in room was found for this guest.");
        // A checked selection is authoritative. Do not silently check out any room
        // whose payment ID the user did not confirm.
        if (request.PaymentIds != null)
        {
            var ids=request.PaymentIds.Distinct().ToHashSet();
            if (ids.Count == 0) return CheckInOperationResult.Fail("Select at least one room to check out.");
            if (ids.Any(id => id <= 0) || ids.Count != rooms.Count(r => ids.Contains(r.Id)))
                return CheckInOperationResult.Fail("Room selection changed. Refresh and confirm checkout again.");
            rooms=rooms.Where(r => ids.Contains(r.Id)).ToList();
        }
        else if (request.PaymentId > 0)
        {
            rooms=rooms.Where(r => r.Id == request.PaymentId).ToList();
            if (rooms.Count == 0) return CheckInOperationResult.Fail("Selected room is not checked in. Refresh the calendar and retry.");
        }
        else if (rooms.Count != 1)
            return CheckInOperationResult.Fail("Select the rooms to check out from the confirmation list.");

        await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(billCompany ? IsolationLevel.Serializable : IsolationLevel.ReadCommitted,ct);
        try
        {
            await ReservationChangeAudit.CaptureBeforeAsync(cn, tx, hotelId, request.RegId, ct);
            foreach (var row in rooms)
            {
                await using var p = new SqlCommand(@"
UPDATE dbo.payments SET res_status='check out',DepartureTime=@time,actual_checkout_date=@actualDate
WHERE ID=@id AND hotel_id=@hotel AND reg_id=@reg AND descr='Room Rent'
  AND LOWER(LTRIM(RTRIM(ISNULL(res_status,'')))) IN ('check in','checked in','checkin');", cn, tx);
                p.Parameters.Add("@time", SqlDbType.VarChar, 20).Value = hotelNow.ToString("hh:mm tt", CultureInfo.InvariantCulture);
                p.Parameters.Add("@actualDate", SqlDbType.Date).Value = hotelToday;
                p.Parameters.Add("@id", SqlDbType.Int).Value = row.Id;
                p.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                p.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = request.RegId;
                if (await p.ExecuteNonQueryAsync(ct) != 1)
                    throw new InvalidOperationException("Selected room is no longer checked in. Please refresh.");

                await using var r = new SqlCommand(@"
UPDATE dbo.RoomsTB SET room_status=@roomStatus
WHERE Hotel_id=@hotel AND room_no=@room AND room_category=@category
  AND NOT EXISTS (SELECT 1 FROM dbo.payments x WITH (UPDLOCK,HOLDLOCK)
      WHERE x.hotel_id=@hotel AND LTRIM(RTRIM(ISNULL(x.room_no,'')))=@room
        AND LTRIM(RTRIM(ISNULL(x.descr,'')))='Room Rent'
        AND LOWER(LTRIM(RTRIM(ISNULL(x.res_status,'')))) IN ('check in','checked in','checkin'));", cn, tx);
                r.Parameters.Add("@roomStatus", SqlDbType.VarChar, 30).Value = permissions.HasAction("AllowDirty") ? "CheckOut" : "Available";
                r.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                r.Parameters.Add("@room", SqlDbType.VarChar, 50).Value = row.RoomNo;
                r.Parameters.Add("@category", SqlDbType.VarChar, 150).Value = row.Category;
                await r.ExecuteNonQueryAsync(ct);
            }

            int remainingRooms;
            await using (var chk = new SqlCommand(@"
SELECT COUNT(1) FROM dbo.payments
WHERE hotel_id=@hotel AND reg_id=@reg AND descr='Room Rent'
  AND LOWER(LTRIM(RTRIM(ISNULL(res_status,'')))) NOT IN ('check out','checkout','checked out');", cn, tx))
            {
                chk.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                chk.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = request.RegId;
                remainingRooms = Convert.ToInt32(await chk.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
            }
            var allRooms = remainingRooms == 0;
            if (billCompany && !allRooms) return CheckInOperationResult.Fail("Bill to Company is available only when the last room is checked out.");
            if (allRooms)
            {
                var totals = await LoadTotalsAsync(cn, tx, hotelId, request.RegId, false, ct);

                // The Front Desk drawer uses the latest PaymentsUpdateTB snapshot as the
                // authoritative payment summary. Use the exact same source for checkout
                // validation so a fully-paid guest is not blocked by an older/recomputed
                // payments/PaymentsLog aggregate that can differ from the visible balance.
                var latestRemaining = await GetLatestPaymentUpdateRemainingAsync(
                    cn, tx, hotelId, request.RegId, ct);
                var checkoutRemaining = latestRemaining ?? totals.Remaining;

                var guest = await GetGuestSummaryAsync(cn, tx, hotelId, request.RegId, ct);
                if (billCompany)
                {
                    if (Math.Round(checkoutRemaining,2)<=0) return CheckInOperationResult.Fail("There is no unpaid balance to bill to the company.");
                    var savedCompany=await CorporateLedgerSql.SavedCompanyAsync(cn,tx,hotelId,request.RegId,ct);
                    if(!string.Equals(request.ExpectedHotelId,hotelId,StringComparison.Ordinal) ||
                       !string.Equals(request.ExpectedCompany?.Trim(),savedCompany,StringComparison.OrdinalIgnoreCase) ||
                       request.ExpectedCompanyBalance!=Math.Round(checkoutRemaining,2))
                        return CheckInOperationResult.Fail("The company or remaining balance changed. Reopen checkout and confirm again.");
                    // Keep company debt separate from cash/card received. The unique ledger
                    // invoice and checkout commit together, or both are rolled back.
                    companyInvoiceId = await CorporateLedgerSql.TransferAsync(cn,tx,hotelId,request.RegId,
                        guest?.VisitId??"",guest?.Name??"",Math.Round(checkoutRemaining,2),totals.GrandTotal,
                        totals.PaidAmount,hotelToday,userId,ct);
                    effectivePaymentMethod = "Bill to Company";
                    if (!latestRemaining.HasValue)
                        await UpdatePaymentTotalsAsync(cn,tx,hotelId,request.RegId,ct,paymentMethod:effectivePaymentMethod,requireUpdate:true,statusOverride:"check out");
                    await using var clr = new SqlCommand(@"UPDATE dbo.PaymentsUpdateTB SET remaining_amount='0',payment_method='Bill to Company'
WHERE hotel_id=@hotel AND reg_id=@reg;",cn,tx);
                    clr.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotelId;
                    clr.Parameters.Add("@reg",SqlDbType.VarChar,50).Value=request.RegId;
                    if(await clr.ExecuteNonQueryAsync(ct)==0) throw new InvalidOperationException("The payment summary could not be settled.");
                }
                else if (Math.Round(checkoutRemaining,2)>0 || (!request.Force && Math.Abs(Math.Round(checkoutRemaining,2))>0.005m))
                    return CheckInOperationResult.Fail("Receive the remaining amount before Checkout, or select Bill to Company if eligible.");

                var visitId = guest?.VisitId ?? string.Empty;
                var todayDb = hotelToday.ToString("MM-dd-yyyy", CultureInfo.InvariantCulture);
                var security = totals.RoomSecurity.ToString(CultureInfo.InvariantCulture);
                await using var cmd = new SqlCommand(@"
UPDATE dbo.GuestInformationLogTB
SET res_status='check out',room_security=@security,DepartureTime=@time,
    payment_method=CASE WHEN NULLIF(LTRIM(RTRIM(@checkoutMethod)), '') IS NULL
        THEN payment_method ELSE @checkoutMethod END
WHERE hotel_id=@hotel AND reg_id=@reg;
UPDATE dbo.GuestInformation SET DepartureTime=@time WHERE hotel_id=@hotel AND reg_id=@reg;
UPDATE dbo.PaymentsLogTB SET status='check out',departure_date=@departure WHERE hotel_id=@hotel AND reg_id=@reg;
UPDATE dbo.PaymentsUpdateTB SET status='check out',departure_date=@departure WHERE hotel_id=@hotel AND reg_id=@reg;
UPDATE dbo.LaundryTB SET customerstatus='check out' WHERE hotel_id=@hotel AND reg_id=@reg;
IF NOT EXISTS (SELECT 1 FROM dbo.guestfeedbackTB WHERE hotel_id=@hotel AND reg_id=@reg AND visit_id=@visit)
INSERT INTO dbo.guestfeedbackTB(reg_id,visit_id,email,phone,name,token,hotel_id,date)
VALUES(@reg,@visit,@email,@phone,@name,'1',@hotel,@today);", cn, tx);
                cmd.Parameters.Add("@security", SqlDbType.VarChar, 50).Value = security;
                cmd.Parameters.Add("@checkoutMethod", SqlDbType.NVarChar, 100).Value = effectivePaymentMethod;
                cmd.Parameters.Add("@time", SqlDbType.VarChar, 20).Value = hotelNow.ToString("hh:mm tt", CultureInfo.InvariantCulture);
                cmd.Parameters.Add("@departure", SqlDbType.VarChar, 50).Value = rooms.Last().DepartureDate.HasValue ? FmtLegacyDate(rooms.Last().DepartureDate!.Value) : todayDb;
                cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = request.RegId;
                cmd.Parameters.Add("@visit", SqlDbType.VarChar, 50).Value = visitId;
                cmd.Parameters.Add("@email", SqlDbType.VarChar, 180).Value = guest?.Email ?? string.Empty;
                cmd.Parameters.Add("@phone", SqlDbType.VarChar, 80).Value = guest?.Phone ?? string.Empty;
                cmd.Parameters.Add("@name", SqlDbType.VarChar, 250).Value = guest?.Name ?? string.Empty;
                cmd.Parameters.Add("@today", SqlDbType.VarChar, 50).Value = todayDb;
                await cmd.ExecuteNonQueryAsync(ct);
                await InsertReservationActionLogAsync(cn, tx, hotelId, userId, userName, ip, request.RegId, "CHECK OUT", "Final room checked out; payment validation completed.", ct);
            }

            if (!allRooms)
                await InsertReservationActionLogAsync(cn, tx, hotelId, userId, userName, ip,
                    request.RegId, "CHECK OUT ROOM", "Rooms checked out: " + string.Join(", ", rooms.Select(x => x.RoomNo)) + "; other rooms remain checked in.", ct);
            await tx.CommitAsync(ct);
            foreach (var row in rooms)
            {
                var categoryId = await GetCategoryIdAsync(hotelId, row.Category, ct);
                QueueAvailability(hotelId, string.Empty, userId, userName, ip,
                    row.ArrivalDate ?? hotelToday, row.DepartureDate ?? hotelToday, categoryId);
            }

            var gsum = await GetGuestSummaryAsync(cn, null, hotelId, request.RegId, ct);
            var summary = await LoadTotalsAsync(cn, null, hotelId, request.RegId, false, ct);

            // WebForms parity: on the final room checkout, FBR posting is attempted after
            // the checkout transaction commits. An external FBR failure does not roll back
            // a completed hotel checkout; the warning is returned to the UI instead.
            string fbrInvoiceNo = string.Empty;
            string fbrWarning = string.Empty;
            if (allRooms && fbrEnabled)
            {
                try
                {
                var fbr = await PostToFbrAsync(hotelId, userId, userName, ip,
                    new FbrPostRequest
                    {
                        RegId = request.RegId,
                        VisitId = gsum?.VisitId ?? string.Empty,
                        PaymentMethod = effectivePaymentMethod,
                        FiscalAuthority = request.FiscalAuthority
                    }, ct);
                if (!fbr.Success) fbrWarning = fbr.Message;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Fiscal posting warning after completed checkout for reservation {RegId}", request.RegId);
                    fbrWarning = "Invoice was not posted: " + ex.Message;
                }
                fbrInvoiceNo = await GetExistingFbrInvoiceNoAsync(cn, hotelId, request.RegId, ct);
            }

            var invoiceUrl = allRooms
                ? BuildCheckoutInvoiceUrl(request.RegId, gsum?.VisitId ?? string.Empty, hotelId, userId, userName,
                    effectivePaymentMethod, summary.RoomSecurity, summary.PaidAmount, summary.Payable, fbrInvoiceNo)
                : BuildInvoiceUrl(request.RegId, gsum?.VisitId ?? string.Empty, hotelId, userId, userName,
                    effectivePaymentMethod, "CHECK-OUT", summary.RoomSecurity, 0);

            // WebForms parity: only the FINAL room checkout triggers the one-time
            // checkout email. Partial checkouts do not notify the guest.
            var checkoutEmailStatus = allRooms
                ? await _stayEmail.SendCheckoutOnceAsync(hotelId, request.RegId)
                : "Not applicable (other rooms remain checked in)";

            var checkoutMessage = allRooms ? "Final room checked out successfully." : "Selected room checked out. The reservation balance will be checked on the final room.";
            if (companyInvoiceId.HasValue) checkoutMessage += $" Balance transferred to company invoice CI-{companyInvoiceId.Value}.";
            if (fbrWarning.Length > 0) checkoutMessage += " FBR warning: " + fbrWarning;
            return CheckInOperationResult.Ok(checkoutMessage, request.RegId,
                redirectUrl: invoiceUrl,
                data: new
                {
                    allRoomsCheckedOut = allRooms,
                    companyInvoiceId,
                    rooms = rooms.Select(x => x.RoomNo).ToArray(),
                    fbrInvoiceNo,
                    fbrWarning,
                    checkoutEmailStatus
                });
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync(ct);
            _logger.LogError(ex, "Checkout failed for {RegId}.", request.RegId);
            return CheckInOperationResult.Fail("Unable to checkout. " + ex.Message);
        }
    }

    public async Task<CheckInOperationResult> ExtendReservationAsync(
        string hotelId, string hotelName, string userId, string userName, string ip,
        ExtendReservationRequest request, CancellationToken ct = default)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.RegId))
            return CheckInOperationResult.Fail("Reservation ID is required.");

        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        var status = await GetReservationStatusAsync(cn, null, hotelId, request.RegId, ct);
        if (!IsCheckIn(status) && !IsReservation(status))
            return CheckInOperationResult.Fail("Only an active reservation/check-in can be extended or shortened.");

        var current = await GetCurrentStayAsync(cn, hotelId, request.RegId, ct);
        if (!current.Arrival.HasValue || !current.Departure.HasValue)
            return CheckInOperationResult.Fail("Current reservation dates could not be determined.");
        if (request.NewDepartureDate.Date <= current.Arrival.Value.Date)
            return CheckInOperationResult.Fail("Departure date must be greater than arrival date.");
        if (request.NewDepartureDate.Date == current.Departure.Value.Date)
            return CheckInOperationResult.Fail("Please select a different departure date.");

        // Reservation and checked-in stays can both be extended/shortened from this page.
        // Group bookings still keep their room-level dates separate.
        var reservationType = await GetReservationTypeForGuestUpdateAsync(cn, hotelId, request.RegId, ct);
        if (!IsSingleReservationType(reservationType))
            return CheckInOperationResult.Fail(
                "Stay dates are managed per room for Group reservations.");

        // Match the WebForms UpdateGuestInfo transaction isolation and avoid
        // unnecessary Serializable range locks. Availability is revalidated inside
        // the date-change transaction immediately before the write.
        await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        try
        {
            await ReservationChangeAudit.CaptureBeforeAsync(cn, tx, hotelId, request.RegId, ct);
            var propertyTax = await LoadTaxSettingsAsync(cn, hotelId, ct, tx);
            var dateTaxChoice = new DateChangeTaxChoice
            {
                SelectionConfirmed = false,
                GstPercent = propertyTax.GstPercent,
                BedTaxPercent = propertyTax.BedTaxPercent
            };
            var outcome = await ApplySingleReservationDateAndRateChangeAsync(
                cn, tx, hotelId, request.RegId,
                current.Arrival.Value.Date,
                current.Departure.Value.Date,
                current.Arrival.Value.Date,
                request.NewDepartureDate.Date,
                dateTaxChoice,
                ct);

            await UpdatePaymentTotalsAsync(cn, tx, hotelId, request.RegId, ct);
            var isExtend = request.NewDepartureDate.Date > current.Departure.Value.Date;
            var action = isExtend ? "EXTEND RESERVATION" : "SHRINK RESERVATION";
            var occupancyLog = string.Empty;
            if (isExtend)
            {
                var addedRooms = new List<string>();
                await using var occupancyCmd = new SqlCommand(@"
SELECT room_no,ISNULL(TRY_CONVERT(int,room_adults),0) AS adults,
 ISNULL(TRY_CONVERT(int,room_children),0) AS children,
 ISNULL(TRY_CONVERT(int,room_infants),0) AS infants
FROM dbo.payments
WHERE hotel_id=@hotel AND reg_id=@reg AND LTRIM(RTRIM(ISNULL(descr,'')))='Room Rent'
 AND COALESCE(TRY_CONVERT(date,ArrivalDate,110),TRY_CONVERT(date,ArrivalDate,23),TRY_CONVERT(date,ArrivalDate))=@fromDate
 AND COALESCE(TRY_CONVERT(date,DepartureDate,110),TRY_CONVERT(date,DepartureDate,23),TRY_CONVERT(date,DepartureDate))=@toDate;", cn, tx);
                occupancyCmd.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotelId;
                occupancyCmd.Parameters.Add("@reg",SqlDbType.VarChar,100).Value=request.RegId;
                occupancyCmd.Parameters.Add("@fromDate",SqlDbType.Date).Value=current.Departure.Value.Date;
                occupancyCmd.Parameters.Add("@toDate",SqlDbType.Date).Value=request.NewDepartureDate.Date;
                await using (var reader=await occupancyCmd.ExecuteReaderAsync(ct))
                {
                    while(await reader.ReadAsync(ct))
                        addedRooms.Add($"Room {S(reader,"room_no")}: Adults {I(reader,"adults")}, Children {I(reader,"children")}, Infants {I(reader,"infants")}");
                }
                occupancyLog=addedRooms.Count==0 ? string.Empty : "; " + string.Join("; ",addedRooms);
            }
            await InsertReservationActionLogAsync(
                cn, tx, hotelId, userId, userName, ip, request.RegId, action,
                $"Departure {current.Departure:yyyy-MM-dd} -> {request.NewDepartureDate:yyyy-MM-dd}" + occupancyLog, ct);
            await tx.CommitAsync(ct);

            var availabilityStart = isExtend
                ? current.Departure.Value.Date
                : request.NewDepartureDate.Date;
            var availabilityEnd = isExtend
                ? request.NewDepartureDate.Date
                : current.Departure.Value.Date;
            QueueAvailability(
                hotelId, hotelName, userId, userName, ip,
                availabilityStart, availabilityEnd,
                outcome.CategoryId ?? string.Empty);

            return CheckInOperationResult.Ok(
                isExtend ? "Reservation extended successfully." : "Reservation shortened successfully.",
                request.RegId,
                data: new
                {
                    arrival = current.Arrival.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    departure = request.NewDepartureDate.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    nights = Math.Max(0, (request.NewDepartureDate.Date - current.Arrival.Value.Date).Days),
                    direction = isExtend ? "extend" : "shrink"
                });
        }
        catch (Exception ex)
        {
            try { await tx.RollbackAsync(ct); } catch { }
            _logger.LogError(ex, "Extend/Shrink reservation failed for {RegId}.", request.RegId);
            return CheckInOperationResult.Fail("Unable to change reservation departure. " + ex.Message);
        }
    }

    public async Task<CheckInOperationResult> ApplyDiscountAsync(
        string hotelId, string userId, string userName, string ip,
        ApplyDiscountRequest request, CancellationToken ct = default)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.RegId) || string.IsNullOrWhiteSpace(request.Code))
            return CheckInOperationResult.Fail("Reservation and discount code are required.");

        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        var permissions = await LoadPermissionsAsync(cn, hotelId, userId, ct);
        if (!permissions.HasAny("divdiscount", "Discount", "discount"))
            return CheckInOperationResult.Fail("You do not have permission to apply a discount.");

        string category = string.Empty, planName = string.Empty, planId = string.Empty;
        DateTime start = DateTime.MinValue, end = DateTime.MinValue;
        decimal percentage = 0m;
        await using (var cmd = new SqlCommand(@"
SELECT TOP 1 category,planname,localplanid,discount_code_start,discount_code_end,discount_code_percentage
FROM dbo.Category_plan
WHERE hotel_id=@hotel AND Discount_code=@code;", cn))
        {
            cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            cmd.Parameters.Add("@code", SqlDbType.VarChar, 100).Value = request.Code.Trim();
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            if (!await rd.ReadAsync(ct)) return CheckInOperationResult.Fail("Invalid discount code.");
            category = S(rd, "category");
            planName = S(rd, "planname");
            planId = S(rd, "localplanid");
            start = DateAny(rd["discount_code_start"]) ?? DateTime.MinValue;
            end = DateAny(rd["discount_code_end"]) ?? DateTime.MinValue;
            percentage = M(rd, "discount_code_percentage");
        }

        var today = _hotelClock.GetHotelToday(hotelId).Date;
        if (start == DateTime.MinValue || end == DateTime.MinValue || today < start.Date || today > end.Date)
            return CheckInOperationResult.Fail("Discount code is expired or not active today.");
        if (percentage <= 0) return CheckInOperationResult.Fail("Discount code percentage is invalid.");

        await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(ct);
        try
        {
            if(await CorporateLedgerSql.TransferredAsync(cn,tx,hotelId,request.RegId,ct)>0)
                return CheckInOperationResult.Fail("Reconcile the company invoice before changing this folio.");
            await ReservationChangeAudit.CaptureBeforeAsync(cn, tx, hotelId, request.RegId, ct);
            decimal eligibleTotal = 0m;
            decimal nights = 0m;
            await using (var cmd = new SqlCommand(@"
SELECT ISNULL(SUM(ISNULL(TRY_CONVERT(decimal(18,2),totalamount),0)),0),
       ISNULL(MAX(ISNULL(TRY_CONVERT(decimal(18,2),Nights),0)),0)
FROM dbo.payments
WHERE hotel_id=@hotel AND reg_id=@reg AND descr='Room Rent'
  AND rateplan=@plan AND LTRIM(RTRIM(ISNULL(res_status,'')))='check in';", cn, tx))
            {
                cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = request.RegId.Trim();
                cmd.Parameters.Add("@plan", SqlDbType.VarChar, 100).Value = planId;
                await using var rd = await cmd.ExecuteReaderAsync(ct);
                if (await rd.ReadAsync(ct))
                {
                    eligibleTotal = DbDecimal(rd[0]);
                    nights = DbDecimal(rd[1]);
                }
            }
            if (eligibleTotal <= 0)
                return CheckInOperationResult.Fail($"No checked-in Room Rent row is using the required rate plan {planName}.");

            // Do not apply the same code twice for the same active stay.
            await using (var dup = new SqlCommand(@"
SELECT COUNT(*) FROM dbo.payments
WHERE hotel_id=@hotel AND reg_id=@reg AND descr='Discount Code' AND Type=@code
  AND LTRIM(RTRIM(ISNULL(res_status,''))) IN ('reservation','check in');", cn, tx))
            {
                dup.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                dup.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = request.RegId.Trim();
                dup.Parameters.Add("@code", SqlDbType.VarChar, 100).Value = request.Code.Trim();
                if (Convert.ToInt32(await dup.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) > 0)
                    return CheckInOperationResult.Fail("This discount code is already applied to the reservation.");
            }

            var discount = Math.Round(eligibleTotal * percentage / 100m, 2);
            var visit = await GetVisitIdAsync(cn, tx, hotelId, request.RegId, ct);
            await using (var cmd = new SqlCommand(@"
INSERT INTO dbo.payments
(currentdate,descr,Type,Rate,Nights,totalamount,GST,Bed,reg_id,payment_status,hid,cb_status,res_status,hotel_id,ipAddress,systemUser,systemName)
VALUES(@now,'Discount Code',@code,@negative,@nights,@negative,0,0,@reg,'unpaid',@user,'1','check in',@hotel,@ip,@systemUser,@systemName);", cn, tx))
            {
                cmd.Parameters.Add("@now", SqlDbType.DateTime).Value = _hotelClock.GetHotelNow(hotelId);
                cmd.Parameters.Add("@code", SqlDbType.VarChar, 100).Value = request.Code.Trim();
                cmd.Parameters.Add("@negative", SqlDbType.Decimal).Value = -discount;
                cmd.Parameters.Add("@nights", SqlDbType.Decimal).Value = nights;
                cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = request.RegId.Trim();
                cmd.Parameters.Add("@user", SqlDbType.VarChar, 50).Value = userId;
                cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                cmd.Parameters.Add("@ip", SqlDbType.VarChar, 64).Value = ip;
                cmd.Parameters.Add("@systemUser", SqlDbType.VarChar, 150).Value = userName;
                cmd.Parameters.Add("@systemName", SqlDbType.VarChar, 150).Value = Environment.MachineName;
                await cmd.ExecuteNonQueryAsync(ct);
            }
            await UpdatePaymentTotalsAsync(cn, tx, hotelId, request.RegId, ct);
            await InsertReservationActionLogAsync(cn, tx, hotelId, userId, userName, ip, request.RegId,
                "DISCOUNT CODE", $"{request.Code.Trim()} / {percentage:0.##}% / {discount:0.00}", ct);
            await tx.CommitAsync(ct);
            return CheckInOperationResult.Ok($"Discount code applied successfully ({discount:0.00}).", request.RegId);
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync(ct);
            _logger.LogError(ex, "Discount code failed for {RegId}.", request.RegId);
            return CheckInOperationResult.Fail("Unable to apply discount code. " + ex.Message);
        }
    }

    public async Task<IReadOnlyList<LookupOption>> GetLaundryCategoriesAsync(string hotelId, CancellationToken ct = default)
    {
        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        return await LoadSimpleLookupAsync(cn,
            "SELECT DISTINCT category FROM dbo.LaundryCategoriesTB WHERE hotel_id=@hotel AND category IS NOT NULL ORDER BY category",
            "category", hotelId, ct);
    }

    public async Task<IReadOnlyList<LookupOption>> GetLaundryItemsAsync(string hotelId, string category, CancellationToken ct = default)
    {
        var result = new List<LookupOption>();
        if (string.IsNullOrWhiteSpace(category)) return result;
        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        await using var cmd = new SqlCommand(@"
SELECT category,subcategory,item,ISNULL(TRY_CONVERT(decimal(18,2),rate),0) AS rate
FROM dbo.LaundryCategoriesTB
WHERE hotel_id=@hotel AND category=@category AND item IS NOT NULL
ORDER BY subcategory,item;", cn);
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@category", SqlDbType.VarChar, 150).Value = category.Trim();
        try
        {
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            while (await rd.ReadAsync(ct))
            {
                var item = S(rd, "item");
                var sub = S(rd, "subcategory");
                result.Add(new LookupOption { Value = item, Text = item, Meta = sub, Amount = M(rd, "rate") });
            }
        }
        catch (SqlException ex) { _logger.LogDebug(ex, "Laundry item lookup unavailable."); }
        return result;
    }

    public async Task<CheckInOperationResult> AddLaundryAsync(
        string hotelId, string userId, string userName, string ip,
        LaundryRequest request, CancellationToken ct = default)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.RegId) || request.Quantity <= 0 || string.IsNullOrWhiteSpace(request.Category) || string.IsNullOrWhiteSpace(request.Item))
            return CheckInOperationResult.Fail("Select a laundry category/item and enter a quantity greater than zero.");
        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        var status = await GetReservationStatusAsync(cn, null, hotelId, request.RegId, ct);
        if (!IsReservation(status) && !IsCheckIn(status)) return CheckInOperationResult.Fail("Laundry can only be added to an active reservation/check-in.");

        string subcategory = string.Empty;
        decimal configuredRate = request.Rate;
        await using (var rateCmd = new SqlCommand(@"
SELECT TOP 1 ISNULL(subcategory,''),ISNULL(TRY_CONVERT(decimal(18,2),rate),0)
FROM dbo.LaundryCategoriesTB WHERE hotel_id=@hotel AND category=@category AND item=@item;", cn))
        {
            rateCmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            rateCmd.Parameters.Add("@category", SqlDbType.VarChar, 150).Value = request.Category.Trim();
            rateCmd.Parameters.Add("@item", SqlDbType.VarChar, 150).Value = request.Item.Trim();
            await using var rd = await rateCmd.ExecuteReaderAsync(ct);
            if (await rd.ReadAsync(ct))
            {
                subcategory = Convert.ToString(rd[0]) ?? string.Empty;
                if (configuredRate <= 0) configuredRate = DbDecimal(rd[1]);
            }
        }
        var total = Math.Round(configuredRate * request.Quantity, 2);
        var visit = string.IsNullOrWhiteSpace(request.VisitId) ? await GetVisitIdAsync(cn, null, hotelId, request.RegId, ct) : request.VisitId.Trim();
        await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(ct);
        try
        {
            await ReservationChangeAudit.CaptureBeforeAsync(cn, tx, hotelId, request.RegId, ct);
            int id;
            await using (var cmd = new SqlCommand(@"
INSERT INTO dbo.LaundryTB
(currentdate,quantity,totalamount,status,reg_id,category,subcategory,item,[description],[rate],visit_id,user_id,ipAddress,systemUser,systemName,hotel_id)
OUTPUT INSERTED.ID
VALUES(@current,@qty,@amount,'1',@reg,@category,@sub,@item,@description,@rate,@visit,@user,@ip,@systemUser,@systemName,@hotel);", cn, tx))
            {
                cmd.Parameters.Add("@current", SqlDbType.VarChar, 50).Value = _hotelClock.GetHotelNow(hotelId).ToString("MM-dd-yyyy", CultureInfo.InvariantCulture);
                cmd.Parameters.Add("@qty", SqlDbType.Int).Value = request.Quantity;
                cmd.Parameters.Add("@amount", SqlDbType.Decimal).Value = total;
                cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = request.RegId.Trim();
                cmd.Parameters.Add("@category", SqlDbType.VarChar, 150).Value = request.Category.Trim();
                cmd.Parameters.Add("@sub", SqlDbType.VarChar, 150).Value = Db(subcategory);
                cmd.Parameters.Add("@item", SqlDbType.VarChar, 150).Value = request.Item.Trim();
                cmd.Parameters.Add("@description", SqlDbType.VarChar, 500).Value = request.Item.Trim();
                cmd.Parameters.Add("@rate", SqlDbType.Decimal).Value = configuredRate;
                cmd.Parameters.Add("@visit", SqlDbType.VarChar, 50).Value = visit;
                cmd.Parameters.Add("@user", SqlDbType.VarChar, 50).Value = userId;
                cmd.Parameters.Add("@ip", SqlDbType.VarChar, 64).Value = ip;
                cmd.Parameters.Add("@systemUser", SqlDbType.VarChar, 150).Value = userName;
                cmd.Parameters.Add("@systemName", SqlDbType.VarChar, 150).Value = Environment.MachineName;
                cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                id = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
            }
            await InsertReservationActionLogAsync(cn, tx, hotelId, userId, userName, ip, request.RegId, "ADD LAUNDRY",
                $"{request.Category}/{subcategory}/{request.Item}, qty={request.Quantity}, amount={total:0.00}", ct);
            await tx.CommitAsync(ct);
            return CheckInOperationResult.Ok("Laundry item added successfully.", request.RegId, id);
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync(ct);
            return CheckInOperationResult.Fail("Unable to add laundry. " + ex.Message);
        }
    }

    public async Task<CheckInOperationResult> DeleteLaundryAsync(
        string hotelId, string userId, string userName, string ip,
        string regId, int id, CancellationToken ct = default)
    {
        if (id <= 0 || string.IsNullOrWhiteSpace(regId)) return CheckInOperationResult.Fail("Laundry record is invalid.");
        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(ct);
        try
        {
            if(await CorporateLedgerSql.TransferredAsync(cn,tx,hotelId,regId,ct)>0)
                return CheckInOperationResult.Fail("Reconcile the company invoice before changing this folio.");
            await ReservationChangeAudit.CaptureBeforeAsync(cn, tx, hotelId, regId, ct);
            await using var cmd = new SqlCommand("DELETE FROM dbo.LaundryTB WHERE id=@id AND hotel_id=@hotel AND reg_id=@reg;", cn, tx);
            cmd.Parameters.Add("@id", SqlDbType.Int).Value = id;
            cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId.Trim();
            var changed = await cmd.ExecuteNonQueryAsync(ct);
            if (changed == 0) return CheckInOperationResult.Fail("Laundry item was not found.");
            await InsertReservationActionLogAsync(cn, tx, hotelId, userId, userName, ip, regId, "DELETE LAUNDRY", "Laundry item removed", ct);
            await tx.CommitAsync(ct);
            return CheckInOperationResult.Ok("Laundry item deleted.", regId);
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync(ct);
            return CheckInOperationResult.Fail("Unable to delete laundry. " + ex.Message);
        }
    }

    public async Task<CheckInOperationResult> SecurityMovementAsync(
        string hotelId, string userId, string userName, string ip,
        SecurityMovementRequest request, CancellationToken ct = default)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.RegId))
            return CheckInOperationResult.Fail("Reservation ID is required.");

        var movement = (request.Movement ?? "deposit").Trim().ToLowerInvariant();
        if (movement is not ("deposit" or "refund" or "deduct" or "deduction"))
            return CheckInOperationResult.Fail("Invalid room security movement.");

        // WebForms settle flow allows Refund Amount = 0, which means the whole
        // selected security deposit is retained as a deduction. New deposits and
        // direct deductions still require a positive amount.
        var isSelectedSettlement = request.SecurityId > 0 && movement is ("refund" or "deduct" or "deduction");
        if ((!isSelectedSettlement && request.Amount <= 0m) || request.Amount < 0m)
            return CheckInOperationResult.Fail("Enter a valid security amount.");
        if (string.IsNullOrWhiteSpace(request.Note))
            return CheckInOperationResult.Fail("Additional info is required for room security.");

        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);

        // When a specific deposit row is being settled, preserve the original WebForms
        // split behavior: the selected amount is either returned to the guest or kept as
        // a deduction, and the remaining authorized/deposit amount is settled at the same time.
        if (request.SecurityId > 0 && movement is ("refund" or "deduct" or "deduction"))
        {
            decimal originalAmount = 0m;
            string paymentIntentId = string.Empty;
            string chargeId = string.Empty;
            string originalMethod = string.Empty;
            string originalStatus = string.Empty;
            string originalTerminalStatus = string.Empty;

            await using (var selected = new SqlCommand(@"
SELECT TOP 1
       ISNULL(TRY_CONVERT(decimal(18,2),security),0) security,
       ISNULL(payment_intent_id,'') payment_intent_id,
       ISNULL(charge_id,'') charge_id,
       ISNULL(payment_method,'') payment_method,
       ISNULL(status,'') status,
       ISNULL(terminal_status,'') terminal_status
FROM dbo.RoomSecurityTB
WHERE id=@id AND hotel_id=@hotel AND reg_id=@reg;", cn))
            {
                selected.Parameters.Add("@id", SqlDbType.Int).Value = request.SecurityId;
                selected.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                selected.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = request.RegId.Trim();
                try
                {
                    await using var rd = await selected.ExecuteReaderAsync(ct);
                    if (!await rd.ReadAsync(ct)) return CheckInOperationResult.Fail("The selected security deposit no longer exists.");
                    originalAmount = Math.Abs(M(rd, "security"));
                    paymentIntentId = S(rd, "payment_intent_id");
                    chargeId = S(rd, "charge_id");
                    originalMethod = S(rd, "payment_method");
                    originalStatus = S(rd, "status");
                    originalTerminalStatus = S(rd, "terminal_status");
                }
                catch (SqlException)
                {
                    // Legacy RoomSecurityTB may not yet have payment metadata columns.
                    await using var fallback = new SqlCommand(@"
SELECT TOP 1 ISNULL(TRY_CONVERT(decimal(18,2),security),0) security, ISNULL(status,'') status
FROM dbo.RoomSecurityTB WHERE id=@id AND hotel_id=@hotel AND reg_id=@reg;", cn);
                    fallback.Parameters.Add("@id", SqlDbType.Int).Value = request.SecurityId;
                    fallback.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                    fallback.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = request.RegId.Trim();
                    await using var rd = await fallback.ExecuteReaderAsync(ct);
                    if (!await rd.ReadAsync(ct)) return CheckInOperationResult.Fail("The selected security deposit no longer exists.");
                    originalAmount = Math.Abs(M(rd, "security"));
                    originalStatus = S(rd, "status");
                }
            }

            if (!originalStatus.Equals("Deposit", StringComparison.OrdinalIgnoreCase) || originalAmount <= 0m)
                return CheckInOperationResult.Fail("Only an active security deposit can be settled.");

            if (IsClosedRoomSecurityStatus(originalTerminalStatus))
                return CheckInOperationResult.Fail("This security deposit has already been settled.");

            if (request.Amount > originalAmount + 0.005m)
                return CheckInOperationResult.Fail("Settlement amount cannot exceed the selected security deposit.");

            var isRefundSelection = movement == "refund";
            var refundAmount = isRefundSelection ? request.Amount : Math.Max(0m, originalAmount - request.Amount);
            var deductionAmount = isRefundSelection ? Math.Max(0m, originalAmount - request.Amount) : request.Amount;

            // Card pre-authorizations must be released/captured/refunded at Stripe
            // before the PMS rows are posted. WebForms identifies a card security
            // row by either PaymentIntent or Charge, so support both.
            if (!string.IsNullOrWhiteSpace(paymentIntentId) || !string.IsNullOrWhiteSpace(chargeId))
            {
                try
                {
                    var stripe = await GetStripeSettingsAsync(cn, hotelId, ct);
                    if (stripe.Secret.Length == 0)
                        return CheckInOperationResult.Fail("Stripe is not configured for this hotel.");

                    JsonElement piRoot = default;
                    var stripeStatus = string.Empty;
                    var currency = string.Empty;
                    long providerAmountMinor = 0;

                    if (string.IsNullOrWhiteSpace(paymentIntentId) && !string.IsNullOrWhiteSpace(chargeId))
                    {
                        using var chargeDoc = await StripeRequestAsync(stripe, HttpMethod.Get,
                            $"https://api.stripe.com/v1/charges/{Uri.EscapeDataString(chargeId)}", null, ct);
                        var chargeRoot = chargeDoc.RootElement;
                        paymentIntentId = JsonString(chargeRoot, "payment_intent");
                        currency = JsonString(chargeRoot, "currency");
                        providerAmountMinor = JsonLong(chargeRoot, "amount");
                        if (string.IsNullOrWhiteSpace(paymentIntentId))
                            stripeStatus = chargeRoot.TryGetProperty("captured", out var capturedEl) && capturedEl.ValueKind == JsonValueKind.True ? "succeeded" : "unknown";
                    }

                    if (!string.IsNullOrWhiteSpace(paymentIntentId))
                    {
                        using var piDoc = await StripeRequestAsync(stripe, HttpMethod.Get,
                            $"https://api.stripe.com/v1/payment_intents/{Uri.EscapeDataString(paymentIntentId)}", null, ct);
                        piRoot = piDoc.RootElement.Clone();
                        stripeStatus = JsonString(piRoot, "status");
                        if (string.IsNullOrWhiteSpace(currency)) currency = JsonString(piRoot, "currency");
                        if (providerAmountMinor <= 0) providerAmountMinor = JsonLong(piRoot, "amount");
                        if (string.IsNullOrWhiteSpace(chargeId)) chargeId = JsonString(piRoot, "latest_charge");
                    }

                    var factor = IsZeroDecimalCurrency(currency) ? 1m : 100m;
                    var providerAmountMajor = providerAmountMinor > 0 ? providerAmountMinor / factor : originalAmount;
                    if (providerAmountMajor > 0) originalAmount = providerAmountMajor;

                    var deductionMinor = checked((long)Math.Round(deductionAmount * factor, MidpointRounding.AwayFromZero));
                    var refundMinor = checked((long)Math.Round(refundAmount * factor, MidpointRounding.AwayFromZero));

                    if (stripeStatus.Equals("requires_capture", StringComparison.OrdinalIgnoreCase))
                    {
                        if (deductionMinor <= 0)
                        {
                            await StripeRequestAsync(stripe, HttpMethod.Post,
                                $"https://api.stripe.com/v1/payment_intents/{Uri.EscapeDataString(paymentIntentId)}/cancel",
                                new Dictionary<string, string> { ["cancellation_reason"] = "requested_by_customer" }, ct);
                        }
                        else
                        {
                            using var captured = await StripeRequestAsync(stripe, HttpMethod.Post,
                                $"https://api.stripe.com/v1/payment_intents/{Uri.EscapeDataString(paymentIntentId)}/capture",
                                new Dictionary<string, string> { ["amount_to_capture"] = deductionMinor.ToString(CultureInfo.InvariantCulture) }, ct);
                            if (string.IsNullOrWhiteSpace(chargeId)) chargeId = JsonString(captured.RootElement, "latest_charge");
                        }
                    }
                    else if (stripeStatus.Equals("succeeded", StringComparison.OrdinalIgnoreCase))
                    {
                        if (refundMinor > 0)
                        {
                            if (string.IsNullOrWhiteSpace(chargeId))
                                return CheckInOperationResult.Fail("Stripe charge ID is missing for this captured security payment.");
                            await StripeRequestAsync(stripe, HttpMethod.Post, "https://api.stripe.com/v1/refunds",
                                new Dictionary<string, string>
                                {
                                    ["charge"] = chargeId,
                                    ["amount"] = refundMinor.ToString(CultureInfo.InvariantCulture)
                                }, ct);
                        }
                    }
                    else if (stripeStatus.Equals("canceled", StringComparison.OrdinalIgnoreCase))
                    {
                        if (deductionAmount > 0.005m)
                            return CheckInOperationResult.Fail("Stripe has already released this security hold. A deduction can no longer be captured from it.");
                    }
                    else
                    {
                        return CheckInOperationResult.Fail("The Stripe security authorization is not in a settleable state: " + stripeStatus);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Stripe room-security settlement failed for {RegId} / {PaymentIntentId} / {ChargeId}.", request.RegId, paymentIntentId, chargeId);
                    return CheckInOperationResult.Fail("Unable to settle the card security authorization. " + ex.Message);
                }
            }

            await using var settleTx = (SqlTransaction)await cn.BeginTransactionAsync(ct);
            try
            {
            await ReservationChangeAudit.CaptureBeforeAsync(cn, settleTx, hotelId, request.RegId, ct);
                var baseMethod = !string.IsNullOrWhiteSpace(originalMethod) ? originalMethod : (request.Method ?? string.Empty);
                if (refundAmount > 0.005m)
                {
                    await InsertSecurityMovementInternalAsync(cn, settleTx, hotelId, userId, userName, ip,
                        new SecurityMovementRequest
                        {
                            RegId = request.RegId, VisitId = request.VisitId, Amount = refundAmount,
                            Note = request.Note, Method = baseMethod, Movement = "refund",
                            SecurityId = request.SecurityId, PaymentIntentId = paymentIntentId, ChargeId = chargeId
                        }, ct);
                }
                if (deductionAmount > 0.005m)
                {
                    await InsertSecurityMovementInternalAsync(cn, settleTx, hotelId, userId, userName, ip,
                        new SecurityMovementRequest
                        {
                            RegId = request.RegId, VisitId = request.VisitId, Amount = deductionAmount,
                            Note = request.Note, Method = baseMethod, Movement = "deduct",
                            SecurityId = request.SecurityId, PaymentIntentId = paymentIntentId, ChargeId = chargeId
                        }, ct);
                }

                // Optional terminal_status exists in the newer security schema.
                // Mark the selected deposit itself as settled by row ID; this covers
                // PaymentIntent-backed, charge-only and cash deposits.
                try
                {
                    await using var update = new SqlCommand(@"
UPDATE dbo.RoomSecurityTB
SET terminal_status='settled'
WHERE id=@id
  AND hotel_id=@hotel
  AND reg_id=@reg
  AND LOWER(LTRIM(RTRIM(ISNULL(terminal_status,''))))
      NOT IN ('settled','canceled','cancelled','captured','released','refunded');", cn, settleTx);
                    update.Parameters.Add("@id", SqlDbType.Int).Value = request.SecurityId;
                    update.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                    update.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = request.RegId.Trim();

                    var marked = await update.ExecuteNonQueryAsync(ct);
                    if (marked == 0)
                        throw new InvalidOperationException("This security deposit has already been settled.");
                }
                catch (SqlException)
                {
                    // Legacy RoomSecurityTB installations may not have terminal_status.
                    // Those databases continue to use the compatibility matching below.
                }

                if (deductionAmount > 0.005m)
                {
                    await InsertSecurityDeductionFinancialRowsAsync(
                        cn, settleTx, hotelId, request.RegId, request.VisitId,
                        userId, userName, ip, deductionAmount,
                        string.IsNullOrWhiteSpace(paymentIntentId) ? string.Empty : paymentIntentId,
                        string.IsNullOrWhiteSpace(chargeId) ? string.Empty : chargeId,
                        ct);
                }

                await UpdatePaymentTotalsAsync(cn, settleTx, hotelId, request.RegId, ct);
                await InsertReservationActionLogAsync(cn, settleTx, hotelId, userId, userName, ip, request.RegId,
                    "ROOM SECURITY SETTLEMENT",
                    $"Refund: {refundAmount:0.00}; Deduction: {deductionAmount:0.00}", ct);
                await settleTx.CommitAsync(ct);
                return CheckInOperationResult.Ok("Room security settled successfully.", request.RegId);
            }
            catch (Exception ex)
            {
                await settleTx.RollbackAsync(ct);
                return CheckInOperationResult.Fail("Unable to save the room security settlement. " + ex.Message);
            }
        }

        // Card-security authorizations may arrive through two safe paths:
        // 1) Stripe webhook (the production WebForms behavior), and
        // 2) the MVC page fallback used for simulated/local Terminal testing.
        // Never create a second Deposit row for the same Stripe PaymentIntent.
        if (movement == "deposit" && !string.IsNullOrWhiteSpace(request.PaymentIntentId))
        {
            try
            {
                await using var existing = new SqlCommand(@"
SELECT TOP 1 id
FROM dbo.RoomSecurityTB
WHERE hotel_id=@hotel
  AND reg_id=@reg
  AND status='Deposit'
  AND payment_intent_id=@pi
ORDER BY id DESC;", cn);
                existing.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                existing.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = request.RegId.Trim();
                existing.Parameters.Add("@pi", SqlDbType.VarChar, 200).Value = request.PaymentIntentId.Trim();

                var existingId = await existing.ExecuteScalarAsync(ct);
                if (existingId != null && existingId != DBNull.Value)
                {
                    var existingBalance = await GetRoomSecurityBalanceAsync(cn, null, hotelId, request.RegId, ct);
                    return CheckInOperationResult.Ok(
                        "Room security already saved.",
                        request.RegId,
                        Convert.ToInt32(existingId, CultureInfo.InvariantCulture),
                        data: new { duplicate = true, securityBalance = existingBalance });
                }
            }
            catch (SqlException ex)
            {
                // Older RoomSecurityTB schemas do not have payment_intent_id.
                _logger.LogDebug(ex, "RoomSecurityTB payment-intent duplicate check skipped for legacy schema.");
            }
        }

        var currentBalance = await GetRoomSecurityBalanceAsync(cn, null, hotelId, request.RegId, ct);
        if ((movement is ("refund" or "deduct" or "deduction")) && request.Amount > currentBalance + 0.005m)
            return CheckInOperationResult.Fail("Refund/Deduction cannot exceed the refundable security balance.");

        await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(ct);
        try
        {
            await ReservationChangeAudit.CaptureBeforeAsync(cn, tx, hotelId, request.RegId, ct);
            await InsertSecurityMovementInternalAsync(cn, tx, hotelId, userId, userName, ip, request, ct);
            await UpdatePaymentTotalsAsync(cn, tx, hotelId, request.RegId, ct);
            await InsertReservationActionLogAsync(cn, tx, hotelId, userId, userName, ip, request.RegId,
                "ROOM SECURITY " + movement.ToUpperInvariant(), $"Amount: {request.Amount:0.00}", ct);
            await tx.CommitAsync(ct);
            return CheckInOperationResult.Ok("Room security updated.", request.RegId);
        }
        catch (SqlException ex) when ((ex.Number == 2601 || ex.Number == 2627) &&
                                      ex.Message.Contains("UX_RoomSecurityTB_Deposit_PaymentIntent", StringComparison.OrdinalIgnoreCase))
        {
            await tx.RollbackAsync(ct);
            _logger.LogError(ex, "RoomSecurityTB has an outdated unique index blocking deposit for hotel {HotelId}, reservation {RegId}", hotelId, request.RegId);
            return CheckInOperationResult.Fail(
                "Room security could not be saved because the database has an outdated security-deposit index. " +
                "Apply the RoomSecurityTB unique-index migration, then retry.");
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync(ct);
            return CheckInOperationResult.Fail("Unable to update room security. " + ex.Message);
        }
    }

    public async Task<CheckInOperationResult> AddCompanyAsync(string hotelId, CompanySourceRequest request, CancellationToken ct = default)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.Value) || request.Value == "--Select--") return CheckInOperationResult.Fail("Company name is required.");
        await using var cn = new SqlConnection(_connectionString); await cn.OpenAsync(ct);
        try
        {
            await using var cmd = new SqlCommand(@"
IF EXISTS(SELECT 1 FROM dbo.CompaniesTB WHERE hotel_id=@hotel AND company=@value AND ISNULL(is_active,1)=0)
 THROW 51000, 'This company is inactive. Activate it in Company Accounts first.', 1;
IF NOT EXISTS(SELECT 1 FROM dbo.CompaniesTB WHERE hotel_id=@hotel AND company=@value)
INSERT INTO dbo.CompaniesTB(company,hotel_id,systemUser,systemName,ipAddress,contactperson,email,phoneno,address,country)
VALUES(@value,@hotel,'MVC',@systemName,'',@person,@email,@phone,@address,@country);", cn);
            cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            cmd.Parameters.Add("@value", SqlDbType.VarChar, 250).Value = request.Value.Trim();
            cmd.Parameters.Add("@systemName", SqlDbType.VarChar, 150).Value = Environment.MachineName;
            cmd.Parameters.Add("@person", SqlDbType.VarChar, 250).Value = Db(request.ContactPerson);
            cmd.Parameters.Add("@email", SqlDbType.VarChar, 250).Value = Db(request.Email);
            cmd.Parameters.Add("@phone", SqlDbType.VarChar, 100).Value = Db(request.Phone);
            cmd.Parameters.Add("@address", SqlDbType.VarChar, 500).Value = Db(request.Address);
            cmd.Parameters.Add("@country", SqlDbType.VarChar, 150).Value = Db(request.Country);
            await cmd.ExecuteNonQueryAsync(ct);
            return CheckInOperationResult.Ok("Company saved.");
        }
        catch (Exception ex) { return CheckInOperationResult.Fail("Unable to save company. " + ex.Message); }
    }

    public async Task<CheckInOperationResult> DeleteCompanyAsync(string hotelId, string value, CancellationToken ct = default)
    {
        await using var cn = new SqlConnection(_connectionString); await cn.OpenAsync(ct);
        try
        {
            await using var cmd = new SqlCommand("UPDATE dbo.CompaniesTB SET is_active=0 WHERE hotel_id=@hotel AND company=@value;", cn);
            cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            cmd.Parameters.Add("@value", SqlDbType.VarChar, 250).Value = value?.Trim() ?? string.Empty;
            await cmd.ExecuteNonQueryAsync(ct);
            return CheckInOperationResult.Ok("Company deactivated.");
        }
        catch (Exception ex) { return CheckInOperationResult.Fail("Unable to delete company. " + ex.Message); }
    }

    public async Task<CheckInOperationResult> AddSourceAsync(string hotelId, CompanySourceRequest request, CancellationToken ct = default)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.Value) || request.Value == "--Select--") return CheckInOperationResult.Fail("Source name is required.");
        await using var cn = new SqlConnection(_connectionString); await cn.OpenAsync(ct);
        try
        {
            await using var cmd = new SqlCommand(@"
IF NOT EXISTS(SELECT 1 FROM dbo.SourceTB WHERE hotel_id=@hotel AND source=@value)
INSERT INTO dbo.SourceTB(source,hotel_id,systemUser,systemName,ipAddress) VALUES(@value,@hotel,'MVC',@systemName,'');", cn);
            cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            cmd.Parameters.Add("@value", SqlDbType.VarChar, 250).Value = request.Value.Trim();
            cmd.Parameters.Add("@systemName", SqlDbType.VarChar, 150).Value = Environment.MachineName;
            await cmd.ExecuteNonQueryAsync(ct);
            return CheckInOperationResult.Ok("Source saved.");
        }
        catch (Exception ex) { return CheckInOperationResult.Fail("Unable to save source. " + ex.Message); }
    }

    public async Task<CheckInOperationResult> DeleteSourceAsync(string hotelId, string value, CancellationToken ct = default)
    {
        await using var cn = new SqlConnection(_connectionString); await cn.OpenAsync(ct);
        try
        {
            await using var cmd = new SqlCommand("DELETE FROM dbo.SourceTB WHERE hotel_id=@hotel AND source=@value;", cn);
            cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            cmd.Parameters.Add("@value", SqlDbType.VarChar, 250).Value = value?.Trim() ?? string.Empty;
            await cmd.ExecuteNonQueryAsync(ct);
            return CheckInOperationResult.Ok("Source deleted.");
        }
        catch (Exception ex) { return CheckInOperationResult.Fail("Unable to delete source. " + ex.Message); }
    }

    public async Task<object> GetPaymentAuditAsync(string hotelId, int logId, CancellationToken ct = default)
    {
        if (logId <= 0) return new { ok = false, message = "Invalid payment log id." };

        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);

        // Keep the Check-In audit result aligned with the existing Web Forms page:
        // Created Date, Username and IP Address are the user-facing audit details.
        // SystemName is retained in the response for compatibility, but payment/refund
        // gateway identifiers are intentionally not returned to this UI endpoint.
        await using var cmd = new SqlCommand(@"
SELECT TOP (1)
    pl.currentdate AS CreatedDateTime,
    COALESCE(NULLIF(LTRIM(RTRIM(ha.username)), ''), NULLIF(LTRIM(RTRIM(pl.systemUser)), ''), '') AS Username,
    ISNULL(pl.ipAddress, '') AS IpAddress,
    ISNULL(pl.systemName, '') AS SystemName
FROM dbo.PaymentsLogTB pl
LEFT JOIN dbo.Hms_accounts ha
       ON CONVERT(varchar(50), ha.user_id) = CONVERT(varchar(50), pl.user_id)
WHERE pl.hotel_id = @hotel
  AND pl.id = @id;", cn);

        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@id", SqlDbType.Int).Value = logId;

        try
        {
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            if (!await rd.ReadAsync(ct)) return new { ok = false, message = "Payment log not found." };

            return new
            {
                ok = true,
                createdDateTime = DateAny(rd["CreatedDateTime"])?.ToString("dd MMM yyyy hh:mm tt", CultureInfo.InvariantCulture)
                                  ?? S(rd, "CreatedDateTime"),
                username = S(rd, "Username"),
                ipAddress = S(rd, "IpAddress"),
                systemName = S(rd, "SystemName")
            };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unable to load payment audit {PaymentLogId} for hotel {HotelId}.", logId, hotelId);
            return new { ok = false, message = "Unable to load payment log." };
        }
    }

    public async Task<TerminalPaymentResult> StripeCreateAsync(string hotelId, TerminalPaymentRequest request, CancellationToken ct = default)
    {
        if (request == null || request.Amount <= 0) return TerminalFail("Amount must be greater than zero.");
        try
        {
            await using var cn = new SqlConnection(_connectionString); await cn.OpenAsync(ct);
            var stripe = await GetStripeSettingsAsync(cn, hotelId, ct);
            if (stripe.Secret.Length == 0) return TerminalFail("Stripe is not configured for this hotel.");
            var currency = string.IsNullOrWhiteSpace(request.Currency) ? "gbp" : request.Currency.Trim().ToLowerInvariant();
            var amountMinor = checked((long)Math.Round(request.Amount * 100m, MidpointRounding.AwayFromZero));
            var form = new Dictionary<string, string>
            {
                ["amount"] = amountMinor.ToString(CultureInfo.InvariantCulture),
                ["currency"] = currency,

                // Stripe Terminal server-driven readers only process card-present PaymentIntents.
                // Using "card" here creates an online-card PaymentIntent and Stripe rejects it
                // when /terminal/readers/{id}/process_payment_intent is called.
                ["payment_method_types[]"] = "card_present",

                // Normal terminal payment = immediate capture.
                // Room-security card hold = authorize only and leave the PI in requires_capture.
                ["capture_method"] = request.SecurityHold ? "manual" : "automatic",

                ["metadata[hotel_id]"] = hotelId ?? string.Empty,
                ["metadata[reg_id]"] = request.RegId ?? string.Empty,
                ["metadata[visit_id]"] = request.VisitId ?? string.Empty,
                ["metadata[note]"] = request.Note ?? string.Empty,
                ["metadata[description]"] = request.Note ?? string.Empty,
                ["metadata[source]"] = "pdq_terminal",
                ["metadata[payment_for]"] = request.SecurityHold ? "security_deposit" : "reservation_payment",
                ["metadata[payment_method]"] = request.SecurityHold ? "PDQ Hold" : "Card Payment",
                ["metadata[webhook_action]"] = request.SecurityHold ? "save_room_security_deposit" : "save_payment"
            };
            var doc = await StripeRequestAsync(stripe, HttpMethod.Post, "https://api.stripe.com/v1/payment_intents", form, ct);
            var id = JsonString(doc.RootElement, "id");
            var status = JsonString(doc.RootElement, "status");
            return new TerminalPaymentResult { Success = id.Length > 0, Message = id.Length > 0 ? "Payment intent created." : "Stripe did not return a payment intent.", PaymentIntentId = id, Status = status, Amount = request.Amount };
        }
        catch (Exception ex) { return TerminalFail("Stripe create failed. " + ex.Message); }
    }

    public async Task<TerminalPaymentResult> StripeProcessAsync(string hotelId, TerminalPaymentRequest request, CancellationToken ct = default)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.ReaderId) || string.IsNullOrWhiteSpace(request.PaymentIntentId))
            return TerminalFail("Reader and payment intent are required.");
        try
        {
            await using var cn = new SqlConnection(_connectionString); await cn.OpenAsync(ct);
            var stripe = await GetStripeSettingsAsync(cn, hotelId, ct);
            if (stripe.Secret.Length == 0) return TerminalFail("Stripe is not configured for this hotel.");

            if (request.Simulate)
            {
                // WebForms parity: simulation is a SEPARATE action that runs only after
                // process_payment_intent has handed the PaymentIntent to the test reader.
                // Do not call process_payment_intent again from the simulator button.
                var sim = string.IsNullOrWhiteSpace(request.SimulationResult)
                    ? "success"
                    : request.SimulationResult.Trim().ToLowerInvariant();

                var formSim = new Dictionary<string, string>();
                if (sim == "decline" || sim == "declined")
                {
                    formSim["type"] = "card";
                    formSim["card[number]"] = "4000000000000002";
                    formSim["card[exp_month]"] = "12";
                    formSim["card[exp_year]"] = "34";
                    formSim["card[cvc]"] = "123";
                }
                else if (sim == "insufficient_funds")
                {
                    formSim["type"] = "card";
                    formSim["card[number]"] = "4000000000009995";
                    formSim["card[exp_month]"] = "12";
                    formSim["card[exp_year]"] = "34";
                    formSim["card[cvc]"] = "123";
                }
                else
                {
                    formSim["type"] = "card_present";
                }

                var simDoc = await StripeRequestAsync(stripe, HttpMethod.Post,
                    $"https://api.stripe.com/v1/test_helpers/terminal/readers/{Uri.EscapeDataString(request.ReaderId)}/present_payment_method", formSim, ct);
                var simAction = JsonObject(simDoc.RootElement, "action");
                var simStatus = simAction.HasValue ? JsonString(simAction.Value, "status") : "in_progress";
                return new TerminalPaymentResult
                {
                    Success = true,
                    Message = "Simulated card presented to Stripe test reader.",
                    PaymentIntentId = request.PaymentIntentId.Trim(),
                    Status = simStatus,
                    Amount = request.Amount
                };
            }

            var doc = await StripeRequestAsync(stripe, HttpMethod.Post,
                $"https://api.stripe.com/v1/terminal/readers/{Uri.EscapeDataString(request.ReaderId)}/process_payment_intent",
                new Dictionary<string, string> { ["payment_intent"] = request.PaymentIntentId.Trim() }, ct);
            var action = JsonObject(doc.RootElement, "action");
            var actionStatus = action.HasValue ? JsonString(action.Value, "status") : string.Empty;
            return new TerminalPaymentResult
            {
                Success = !actionStatus.Equals("failed", StringComparison.OrdinalIgnoreCase),
                Message = actionStatus.Equals("failed", StringComparison.OrdinalIgnoreCase) ? "Reader reported a failed action." : "Payment sent to reader.",
                PaymentIntentId = request.PaymentIntentId.Trim(), Status = actionStatus, Amount = request.Amount
            };
        }
        catch (Exception ex) { return TerminalFail("Stripe reader processing failed. " + ex.Message); }
    }

    public async Task<TerminalPaymentResult> StripeStatusAsync(string hotelId, string paymentIntentId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(paymentIntentId)) return TerminalFail("Payment intent is required.");
        try
        {
            await using var cn = new SqlConnection(_connectionString); await cn.OpenAsync(ct);
            var stripe = await GetStripeSettingsAsync(cn, hotelId, ct);
            var doc = await StripeRequestAsync(stripe, HttpMethod.Get,
                $"https://api.stripe.com/v1/payment_intents/{Uri.EscapeDataString(paymentIntentId.Trim())}", null, ct);
            var root = doc.RootElement;
            var status = JsonString(root, "status");
            var latestCharge = JsonString(root, "latest_charge");
            string receipt = string.Empty;
            if (latestCharge.Length > 0)
            {
                try
                {
                    var ch = await StripeRequestAsync(stripe, HttpMethod.Get,
                        $"https://api.stripe.com/v1/charges/{Uri.EscapeDataString(latestCharge)}", null, ct);
                    receipt = JsonString(ch.RootElement, "receipt_url");
                }
                catch { }
            }
            var success = status.Equals("succeeded", StringComparison.OrdinalIgnoreCase)
                || status.Equals("requires_capture", StringComparison.OrdinalIgnoreCase);
            return new TerminalPaymentResult
            {
                Success = success,
                Message = success ? (status == "requires_capture" ? "Card authorized; capture is pending." : "Payment succeeded.") : "Payment status: " + status,
                PaymentIntentId = paymentIntentId.Trim(), Status = status, ChargeId = latestCharge, ReceiptUrl = receipt,
                Amount = JsonLong(root, "amount") / 100m
            };
        }
        catch (Exception ex) { return TerminalFail("Unable to read Stripe status. " + ex.Message); }
    }

    public async Task<TerminalPaymentResult> StripeCancelAsync(string hotelId, TerminalPaymentRequest request, CancellationToken ct = default)
    {
        try
        {
            await using var cn = new SqlConnection(_connectionString); await cn.OpenAsync(ct);
            var stripe = await GetStripeSettingsAsync(cn, hotelId, ct);
            if (!string.IsNullOrWhiteSpace(request.ReaderId))
            {
                try
                {
                    await StripeRequestAsync(stripe, HttpMethod.Post,
                        $"https://api.stripe.com/v1/terminal/readers/{Uri.EscapeDataString(request.ReaderId.Trim())}/cancel_action",
                        new Dictionary<string, string>(), ct);
                }
                catch (Exception ex) { _logger.LogDebug(ex, "Stripe reader cancel_action failed."); }
            }
            if (!string.IsNullOrWhiteSpace(request.PaymentIntentId))
            {
                try
                {
                    await StripeRequestAsync(stripe, HttpMethod.Post,
                        $"https://api.stripe.com/v1/payment_intents/{Uri.EscapeDataString(request.PaymentIntentId.Trim())}/cancel",
                        new Dictionary<string, string> { ["cancellation_reason"] = "abandoned" }, ct);
                }
                catch (Exception ex) { _logger.LogDebug(ex, "Stripe payment intent cancellation failed."); }
            }
            return new TerminalPaymentResult { Success = true, Message = "Terminal action cancelled.", PaymentIntentId = request.PaymentIntentId, Status = "canceled" };
        }
        catch (Exception ex) { return TerminalFail("Unable to cancel terminal action. " + ex.Message); }
    }


    public async Task<TerminalPaymentResult> StripeCheckoutAsync(string hotelId, TerminalPaymentRequest request, CancellationToken ct = default)
    {
        if (request == null || request.Amount <= 0) return TerminalFail("Amount must be greater than zero.");
        if (string.IsNullOrWhiteSpace(request.ReturnBaseUrl)) return TerminalFail("Checkout return URL is missing.");

        try
        {
            await using var cn = new SqlConnection(_connectionString);
            await cn.OpenAsync(ct);

            var stripe = await GetStripeSettingsAsync(cn, hotelId, ct);
            if (stripe.Secret.Length == 0) return TerminalFail("Stripe is not configured for this hotel.");

            var currency = string.IsNullOrWhiteSpace(request.Currency)
                ? "gbp"
                : request.Currency.Trim().ToLowerInvariant();

            var currencyFactor = IsZeroDecimalCurrency(currency) ? 1m : 100m;
            var amountMinor = checked((long)Math.Round(request.Amount * currencyFactor, MidpointRounding.AwayFromZero));
            var baseUrl = request.ReturnBaseUrl.Trim().TrimEnd('/');
            var successUrl = baseUrl + "/CheckIn/Stripe/CheckoutReturn?status=success&session_id={CHECKOUT_SESSION_ID}";
            var cancelUrl = baseUrl + "/CheckIn/Stripe/CheckoutReturn?status=canceled";

            var productName = request.SecurityHold
                ? "Security Deposit Pre-Authorization"
                : "ORA PMS Reservation Payment";

            var form = new Dictionary<string, string>
            {
                ["mode"] = "payment",
                ["payment_method_types[]"] = "card",
                ["line_items[0][price_data][currency]"] = currency,
                ["line_items[0][price_data][unit_amount]"] = amountMinor.ToString(CultureInfo.InvariantCulture),
                ["line_items[0][price_data][product_data][name]"] = productName,
                ["line_items[0][price_data][product_data][description]"] =
                    (request.SecurityHold ? "Security deposit for reservation " : "Reservation ") + (request.RegId ?? string.Empty),
                ["line_items[0][quantity]"] = "1",
                ["metadata[reg_id]"] = request.RegId ?? string.Empty,
                ["metadata[visit_id]"] = request.VisitId ?? string.Empty,
                ["metadata[hotel_id]"] = hotelId ?? string.Empty,
                ["metadata[payment_for]"] = request.SecurityHold ? "security_deposit" : "reservation_payment",
                ["metadata[payment_method]"] = request.SecurityHold ? "Card Pre-Authorization" : "Card Payment",
                ["payment_intent_data[metadata][hotel_id]"] = hotelId ?? string.Empty,
                ["payment_intent_data[metadata][reg_id]"] = request.RegId ?? string.Empty,
                ["payment_intent_data[metadata][visit_id]"] = request.VisitId ?? string.Empty,
                ["payment_intent_data[metadata][payment_for]"] = request.SecurityHold ? "security_deposit" : "reservation_payment",
                ["payment_intent_data[metadata][payment_method]"] = request.SecurityHold ? "Card Pre-Authorization" : "Card Payment",
                ["payment_intent_data[metadata][source]"] = "stripe_checkout",
                ["payment_intent_data[metadata][webhook_action]"] = request.SecurityHold ? "save_room_security_deposit" : "save_payment",
                ["success_url"] = successUrl,
                ["cancel_url"] = cancelUrl
            };

            if (request.SecurityHold)
                form["payment_intent_data[capture_method]"] = "manual";

            if (!string.IsNullOrWhiteSpace(request.Note))
            {
                form["metadata[note]"] = request.Note.Trim();
                form["payment_intent_data[metadata][note]"] = request.Note.Trim();
                form["payment_intent_data[metadata][description]"] = request.Note.Trim();
                form["payment_intent_data[description]"] = request.Note.Trim();
            }

            using var doc = await StripeRequestAsync(
                stripe,
                HttpMethod.Post,
                "https://api.stripe.com/v1/checkout/sessions",
                form,
                ct);

            var sessionId = JsonString(doc.RootElement, "id");
            var checkoutUrl = JsonString(doc.RootElement, "url");

            if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(checkoutUrl))
                return TerminalFail("Stripe did not return a Checkout session URL.");

            return new TerminalPaymentResult
            {
                Success = true,
                Message = "Stripe Checkout session created.",
                SessionId = sessionId,
                CheckoutUrl = checkoutUrl,
                Status = JsonString(doc.RootElement, "status"),
                Amount = request.Amount
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Stripe Checkout creation failed for {RegId}.", request?.RegId);
            return TerminalFail("Unable to create Stripe Checkout. " + ex.Message);
        }
    }

    public async Task<TerminalPaymentResult> StripeCheckoutStatusAsync(string hotelId, string sessionId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            return TerminalFail("Stripe Checkout Session ID is required.");

        try
        {
            await using var cn = new SqlConnection(_connectionString);
            await cn.OpenAsync(ct);

            var stripe = await GetStripeSettingsAsync(cn, hotelId, ct);
            if (stripe.Secret.Length == 0) return TerminalFail("Stripe is not configured for this hotel.");

            using var sessionDoc = await StripeRequestAsync(
                stripe,
                HttpMethod.Get,
                $"https://api.stripe.com/v1/checkout/sessions/{Uri.EscapeDataString(sessionId.Trim())}",
                null,
                ct);

            var session = sessionDoc.RootElement;
            var checkoutStatus = JsonString(session, "status");
            var paymentStatus = JsonString(session, "payment_status");

            string paymentIntentId = string.Empty;
            if (session.TryGetProperty("payment_intent", out var paymentIntentElement))
            {
                if (paymentIntentElement.ValueKind == JsonValueKind.String)
                    paymentIntentId = paymentIntentElement.GetString() ?? string.Empty;
                else if (paymentIntentElement.ValueKind == JsonValueKind.Object)
                    paymentIntentId = JsonString(paymentIntentElement, "id");
            }

            if (string.IsNullOrWhiteSpace(paymentIntentId))
            {
                var pendingStatus = checkoutStatus.Equals("expired", StringComparison.OrdinalIgnoreCase)
                    ? "expired"
                    : paymentStatus;

                return new TerminalPaymentResult
                {
                    Success = false,
                    Message = checkoutStatus.Equals("expired", StringComparison.OrdinalIgnoreCase)
                        ? "Stripe Checkout session expired."
                        : "Waiting for Stripe Checkout payment.",
                    SessionId = sessionId.Trim(),
                    Status = string.IsNullOrWhiteSpace(pendingStatus) ? checkoutStatus : pendingStatus
                };
            }

            using var intentDoc = await StripeRequestAsync(
                stripe,
                HttpMethod.Get,
                $"https://api.stripe.com/v1/payment_intents/{Uri.EscapeDataString(paymentIntentId)}",
                null,
                ct);

            var intent = intentDoc.RootElement;
            var intentStatus = JsonString(intent, "status");
            string chargeId = string.Empty;

            if (intent.TryGetProperty("latest_charge", out var chargeElement))
            {
                if (chargeElement.ValueKind == JsonValueKind.String)
                    chargeId = chargeElement.GetString() ?? string.Empty;
                else if (chargeElement.ValueKind == JsonValueKind.Object)
                    chargeId = JsonString(chargeElement, "id");
            }

            string receiptUrl = string.Empty;
            if (!string.IsNullOrWhiteSpace(chargeId))
            {
                try
                {
                    using var chargeDoc = await StripeRequestAsync(
                        stripe,
                        HttpMethod.Get,
                        $"https://api.stripe.com/v1/charges/{Uri.EscapeDataString(chargeId)}",
                        null,
                        ct);
                    receiptUrl = JsonString(chargeDoc.RootElement, "receipt_url");
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Unable to load Stripe Checkout receipt for {ChargeId}.", chargeId);
                }
            }

            var authorized =
                intentStatus.Equals("requires_capture", StringComparison.OrdinalIgnoreCase);
            var paid =
                paymentStatus.Equals("paid", StringComparison.OrdinalIgnoreCase) ||
                intentStatus.Equals("succeeded", StringComparison.OrdinalIgnoreCase) ||
                authorized;

            var amountMinor = JsonLong(intent, "amount_received");
            if (amountMinor <= 0) amountMinor = JsonLong(intent, "amount");
            var intentCurrency = JsonString(intent, "currency");
            var amountFactor = IsZeroDecimalCurrency(intentCurrency) ? 1m : 100m;

            return new TerminalPaymentResult
            {
                Success = paid,
                Message = authorized
                    ? "Stripe Checkout card pre-authorization completed."
                    : (paid ? "Stripe Checkout payment succeeded." : "Stripe payment status: " + intentStatus),
                SessionId = sessionId.Trim(),
                PaymentIntentId = paymentIntentId,
                ChargeId = chargeId,
                ReceiptUrl = receiptUrl,
                Status = authorized ? "requires_capture" : (paid ? "succeeded" : (string.IsNullOrWhiteSpace(intentStatus) ? paymentStatus : intentStatus)),
                Amount = amountMinor / amountFactor
            };
        }
        catch (Exception ex)
        {
            return TerminalFail("Unable to read Stripe Checkout status. " + ex.Message);
        }
    }

    public async Task<TerminalPaymentResult> CloverPaymentAsync(
        string hotelId, string userId, string userName, string ip,
        TerminalPaymentRequest request, CancellationToken ct = default)
    {
        if (request == null || request.Amount <= 0) return TerminalFail("Amount must be greater than zero.");
        try
        {
            await using var cn = new SqlConnection(_connectionString); await cn.OpenAsync(ct);
            var cfg = await GetCloverSettingsAsync(cn, hotelId, ct);
            if (cfg.AccessToken.Length == 0 || cfg.DeviceId.Length == 0) return TerminalFail("Clover is not configured for this hotel.");
            var externalId = Guid.NewGuid().ToString("N")[..16];
            var amountMinor = checked((long)Math.Round(request.Amount * 100m, MidpointRounding.AwayFromZero));
            var payload = JsonSerializer.Serialize(new { amount = amountMinor, final = true, externalPaymentId = externalId });
            var client = _httpClientFactory.CreateClient();
            using var msg = new HttpRequestMessage(HttpMethod.Post, "https://sandbox.dev.clover.com/connect/v1/payments");
            msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cfg.AccessToken);
            msg.Headers.TryAddWithoutValidation("X-Clover-Device-Id", cfg.DeviceId);
            msg.Headers.TryAddWithoutValidation("X-POS-Id", "TEST-API");
            msg.Headers.TryAddWithoutValidation("Idempotency-Key", externalId);
            msg.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            msg.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var response = await client.SendAsync(msg, ct);
            var raw = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode) return TerminalFail("Clover payment failed: " + ExtractApiError(raw, response.ReasonPhrase));
            using var doc = JsonDocument.Parse(raw);
            var payment = JsonObject(doc.RootElement, "payment") ?? doc.RootElement;
            var paymentId = JsonString(payment, "id");
            var status = JsonString(payment, "result");
            if (status.Length == 0) status = JsonString(payment, "state");

            // Preserve the legacy request token for duplicate protection/audit when the table exists.
            try
            {
                await using var cmd = new SqlCommand(@"
INSERT INTO dbo.CloverRequestsTB(reg_id,externalpaymentid,amount,currentdate,hotel_id,visit_id,status)
VALUES(@reg,@external,@amount,@now,@hotel,@visit,@status);", cn);
                cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = request.RegId ?? string.Empty;
                cmd.Parameters.Add("@external", SqlDbType.VarChar, 100).Value = externalId;
                cmd.Parameters.Add("@amount", SqlDbType.Decimal).Value = request.Amount;
                cmd.Parameters.Add("@now", SqlDbType.DateTime).Value = _hotelClock.GetHotelNow(hotelId);
                cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                cmd.Parameters.Add("@visit", SqlDbType.VarChar, 50).Value = request.VisitId ?? string.Empty;
                cmd.Parameters.Add("@status", SqlDbType.VarChar, 50).Value = status;
                await cmd.ExecuteNonQueryAsync(ct);
            }
            catch (SqlException ex) { _logger.LogDebug(ex, "CloverRequestsTB audit insert skipped."); }

            return new TerminalPaymentResult { Success = true, Message = "Clover payment completed.", PaymentIntentId = paymentId.Length > 0 ? paymentId : externalId, Status = status, Amount = request.Amount };
        }
        catch (Exception ex) { return TerminalFail("Clover payment failed. " + ex.Message); }
    }

    public async Task<CheckInOperationResult> ApplyFbrTaxModeAsync(
        string hotelId, FbrPostRequest request, CancellationToken ct = default,
        string userId = "", string userName = "", string ip = "")
    {
        if (request == null || string.IsNullOrWhiteSpace(request.RegId))
            return CheckInOperationResult.Fail("Reservation ID is required.");

        var selectedMethod = (request.PaymentMethod ?? string.Empty).Trim();
        if (selectedMethod.Length == 0)
            return CheckInOperationResult.Fail("Payment method is required.");

        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);

        var fbrEnabled = await FiscalIntegrationService.HasAnyEnabledIntegrationAsync(cn, hotelId, ct);
        if (!fbrEnabled)
            return CheckInOperationResult.Ok("FBR tax mode is not enabled for this hotel.", request.RegId);

        var existingInvoice = await GetExistingFbrInvoiceNoAsync(cn, hotelId, request.RegId, ct);
        if (IsValidFbrInvoice(existingInvoice))
            return CheckInOperationResult.Ok("FBR invoice is already posted; tax mode was not changed.", request.RegId,
                data: new { fbrInvoiceNo = existingInvoice });

        var hasTax = false;
        await using (var check = new SqlCommand(@"
SELECT CASE WHEN EXISTS
(
    SELECT 1
    FROM dbo.payments
    WHERE hotel_id=@hotel AND reg_id=@reg
      AND (
          ISNULL(TRY_CONVERT(decimal(18,2), GST),0) > 0
          OR ISNULL(TRY_CONVERT(decimal(18,2), Bed),0) > 0
      )
) THEN 1 ELSE 0 END;", cn))
        {
            check.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            check.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = request.RegId.Trim();
            hasTax = Convert.ToInt32(await check.ExecuteScalarAsync(ct) ?? 0, CultureInfo.InvariantCulture) == 1;
        }
        if (!hasTax)
            return CheckInOperationResult.Ok("No charged tax rows require payment-method tax recalculation.", request.RegId);

        await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(ct);
        try
        {
            await ReservationChangeAudit.CaptureBeforeAsync(cn, tx, hotelId, request.RegId, ct);
            var taxes = await LoadTaxSettingsAsync(cn, hotelId, ct, tx);
            var selectedTaxRate = IsCashMethod(selectedMethod) ? taxes.GstPercent : taxes.BankTransferTaxPercent;
            var paymentMethodForDb = IsCashMethod(selectedMethod) ? "Cash" : "Bank Transfer";

            await using (var cmd = new SqlCommand(@"
;WITH PaymentRows AS
(
    SELECT
        p.ID,
        BaseAmount = CAST(ISNULL(TRY_CONVERT(decimal(18,2), NULLIF(LTRIM(RTRIM(CONVERT(varchar(50),p.Rate))),'')),0) AS decimal(18,2)),
        CurrentGst = ISNULL(TRY_CONVERT(decimal(18,2), NULLIF(LTRIM(RTRIM(CONVERT(varchar(50),p.GST))),'')),0),
        CurrentBed = ISNULL(TRY_CONVERT(decimal(18,2), NULLIF(LTRIM(RTRIM(CONVERT(varchar(50),p.Bed))),'')),0),
        CurrentDiscount = ISNULL(TRY_CONVERT(decimal(18,2), NULLIF(LTRIM(RTRIM(CONVERT(varchar(50),p.discount))),'')),0)
    FROM dbo.payments p
    WHERE p.hotel_id=@hotel AND p.reg_id=@reg
      AND ISNULL(p.descr,'')<>'Refund'
      AND ISNULL(p.Type,'') NOT IN ('Refund','Discount Offers')
      AND ISNULL(TRY_CONVERT(decimal(18,2),p.totalamount),0)>0
),
Calc AS
(
    SELECT ID,
           NewGst = CAST(ROUND(CASE WHEN CurrentGst>0 THEN
                             (CASE WHEN BaseAmount>CurrentDiscount THEN BaseAmount-CurrentDiscount ELSE 0 END)*@taxRate/100
                             ELSE 0 END,2) AS decimal(18,2)),
           NewBed = CAST(ROUND(CASE WHEN CurrentBed>0 AND @bedRate>0
                              THEN (CASE WHEN BaseAmount>CurrentDiscount THEN BaseAmount-CurrentDiscount ELSE 0 END)*@bedRate/100
                              ELSE CurrentBed END,2) AS decimal(18,2)),
           NewTotal = CAST(ROUND(
               (CASE WHEN BaseAmount>CurrentDiscount THEN BaseAmount-CurrentDiscount ELSE 0 END) +
               (CASE WHEN CurrentGst>0 THEN (CASE WHEN BaseAmount>CurrentDiscount THEN BaseAmount-CurrentDiscount ELSE 0 END)*@taxRate/100 ELSE 0 END) +
               (CASE WHEN CurrentBed>0 AND @bedRate>0
                    THEN (CASE WHEN BaseAmount>CurrentDiscount THEN BaseAmount-CurrentDiscount ELSE 0 END)*@bedRate/100
                    ELSE CurrentBed END),2) AS decimal(18,2))
    FROM PaymentRows
)
UPDATE p
SET p.GST=CAST(c.NewGst AS varchar(50)),
    p.Bed=CAST(c.NewBed AS varchar(50)),
    p.totalamount=CAST(c.NewTotal AS varchar(50))
FROM dbo.payments p
INNER JOIN Calc c ON c.ID=p.ID;", cn, tx))
            {
                cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = request.RegId.Trim();
                var taxRate = cmd.Parameters.Add("@taxRate", SqlDbType.Decimal);
                taxRate.Precision = 18;
                taxRate.Scale = 2;
                taxRate.Value = selectedTaxRate;
                var bedRate = cmd.Parameters.Add("@bedRate", SqlDbType.Decimal);
                bedRate.Precision = 18;
                bedRate.Scale = 2;
                bedRate.Value = taxes.BedTaxPercent;
                await cmd.ExecuteNonQueryAsync(ct);
            }

            await UpdatePaymentTotalsAsync(cn, tx, hotelId, request.RegId.Trim(), ct, paymentMethodForDb);
            await InsertReservationActionLogAsync(cn, tx, hotelId, userId, userName, ip,
                request.RegId, "FBR TAX MODE", $"Method={paymentMethodForDb}; GST rate={selectedTaxRate:0.##}%", ct);
            await tx.CommitAsync(ct);
            return CheckInOperationResult.Ok(
                $"Tax mode updated for {paymentMethodForDb}.", request.RegId.Trim(),
                data: new { paymentMethod = paymentMethodForDb, taxRate = selectedTaxRate });
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync(ct);
            _logger.LogError(ex, "Unable to apply FBR tax mode for {RegId}.", request.RegId);
            return CheckInOperationResult.Fail("Unable to apply FBR tax mode. " + ex.Message);
        }
    }

    public async Task<CheckInOperationResult> PostToFbrAsync(
        string hotelId, string userId, string userName, string ip,
        FbrPostRequest request, CancellationToken ct = default)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.RegId)) return CheckInOperationResult.Fail("Reservation ID is required.");
        // WebForms October 2026 checkout parity: do NOT recalculate tax or rewrite
        // payment rows while posting. The separate ApplyFbrTaxModeAsync endpoint
        // remains available and unchanged for explicit payment-method selection.
        await using var cn = new SqlConnection(_connectionString); await cn.OpenAsync(ct);
        // Serialize checkout and manual retry posts for one hotel/reservation.
        // The failed-invoice report owns a separate RETRY lock, so neither
        // two manual retries nor a checkout+retry can submit concurrently.
        var fiscalLockName = "ORA:FiscalPost:" + hotelId + ":" + request.RegId.Trim();
        bool fiscalLockAcquired = false;
        await using (var acquire = new SqlCommand(@"
DECLARE @result int;
EXEC @result=sys.sp_getapplock @Resource=@resource,@LockMode='Exclusive',
    @LockOwner='Session',@LockTimeout=60000;
SELECT @result;",cn))
        {
            acquire.CommandTimeout=65;
            acquire.Parameters.Add("@resource",SqlDbType.NVarChar,255).Value=fiscalLockName;
            fiscalLockAcquired=Convert.ToInt32(await acquire.ExecuteScalarAsync(ct))>=0;
        }
        if(!fiscalLockAcquired)
            return CheckInOperationResult.Fail("Another fiscal invoice request is already in progress. Please check its status before retrying.");
        try
        {
        var existing = await GetExistingFbrInvoiceNoAsync(cn, hotelId, request.RegId, ct);
        if (IsValidFbrInvoice(existing)) return CheckInOperationResult.Ok("FBR invoice is already posted.", request.RegId, data: new { fbrInvoiceNo = existing });

        var setting = await GetFbrSettingAsync(cn, hotelId, request.PaymentMethod, request.FiscalAuthority, ct);
        if (!setting.Enabled) return CheckInOperationResult.Fail("No enabled fiscal integration for this hotel.");
        if (setting.PosId <= 0) return CheckInOperationResult.Fail("Fiscal POS ID is missing in HotelFiscalIntegrationTB.");
        if (setting.ApiUrl.Length == 0) return CheckInOperationResult.Fail("Fiscal invoice URL is incomplete in the hotel integration settings.");

        var guest = await GetGuestSummaryAsync(cn, null, hotelId, request.RegId, ct);
        var lines = new List<FbrLine>();
        await using (var cmd = new SqlCommand(@"
SELECT ID,ISNULL(room_no,'') room_no,ISNULL(guestname,'') guestname,ISNULL(descr,'') descr,ISNULL(deductioninfo,'') deductioninfo,
 ISNULL(TRY_CONVERT(decimal(18,2),Nights),0) NightsValue,
 ISNULL(TRY_CONVERT(decimal(18,2),Rate),0) RateValue,
 ISNULL(TRY_CONVERT(decimal(18,2),GST),0) GstValue,
 ISNULL(TRY_CONVERT(decimal(18,2),Bed),0) BedValue,
 ISNULL(TRY_CONVERT(decimal(18,2),discount),0) DiscountValue,
 ISNULL(TRY_CONVERT(decimal(18,2),totalamount),0) TotalValue
FROM dbo.payments
WHERE hotel_id=@hotel AND reg_id=@reg AND ISNULL(descr,'')<>'Refund' AND ISNULL(Type,'') NOT IN ('Refund','Discount Offers')
  AND ISNULL(TRY_CONVERT(decimal(18,2),totalamount),0)>0 ORDER BY ID;", cn))
        {
            cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = request.RegId.Trim();
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            while (await rd.ReadAsync(ct))
                lines.Add(new FbrLine { Id = I(rd, "ID"), RoomNo = S(rd, "room_no"), Description = S(rd, "descr"), DeductionInfo = S(rd, "deductioninfo"), Nights = M(rd, "NightsValue"), Rate = M(rd, "RateValue"), Gst = M(rd, "GstValue"), Bed = M(rd, "BedValue"), Discount = M(rd, "DiscountValue"), Total = M(rd, "TotalValue") });
        }
        if (lines.Count == 0) return CheckInOperationResult.Fail("No charge rows found for FBR posting.");

        // FBR payload parity with the newer WebForms FbrInvoiceService.cs.
        // Only fiscal serialization changes here; checkout/payment/tax workflows remain intact.
        // The fiscal endpoint is resolved from the same enabled route as WebForms.
        var total = lines.Sum(x => x.Total);
        var tax = lines.Sum(x => x.Gst);
        var saleValue = lines.Sum(x => Math.Max(0m, x.Total - x.Gst - x.Bed));
        var discount = lines.Sum(x => x.Discount);
        var quantity = lines.Sum(x => x.Nights > 0m ? x.Nights : 1m);
        var items = lines.Select(x => new
        {
            ItemCode = string.IsNullOrWhiteSpace(setting.ItemCode) ? "ROOM-RENT" : setting.ItemCode,
            PCTCode = string.IsNullOrWhiteSpace(setting.PctCode) ? "99130000" : setting.PctCode,
            ItemName = (x.DeductionInfo.Length > 0 ? x.DeductionInfo : (x.Description.Length > 0 ? x.Description : "Room Rent"))
                + (x.RoomNo.Length > 0 && !((x.DeductionInfo.Length > 0 ? x.DeductionInfo : x.Description).Contains(x.RoomNo, StringComparison.OrdinalIgnoreCase))
                    ? " - Room " + x.RoomNo : string.Empty),
            Quantity = x.Nights > 0m ? x.Nights : 1m,
            TaxRate = setting.TaxRate,
            SaleValue = Math.Max(0m, x.Total - x.Gst - x.Bed),
            TotalAmount = x.Total,
            TaxCharged = x.Gst,
            Discount = x.Discount,
            FurtherTax = 0m,
            InvoiceType = 1,
            RefUSIN = ""
        }).ToArray();
        var payload = new
        {
            FBRInvoiceNumber = "",
            POSID = setting.PosId,
            USIN = request.RegId.Trim() + (string.IsNullOrWhiteSpace(request.VisitId) ? "" : "-" + request.VisitId.Trim()),
            DateTime = _hotelClock.GetHotelNow(hotelId).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            BuyerNTN = "",
            BuyerCNIC = "",
            BuyerName = guest?.Name ?? string.Empty,
            BuyerPhoneNumber = guest?.Phone ?? string.Empty,
            TotalBillAmount = total,
            TotalQuantity = quantity,
            TotalSaleValue = saleValue,
            TotalTaxCharged = tax,
            Discount = discount,
            FurtherTax = 0m,
            PaymentMode = IsCashMethod(request.PaymentMethod) ? 1 : 2,
            RefUSIN = "",
            InvoiceType = 1,
            Items = items
        };

        string raw = string.Empty, invoiceNo = string.Empty;
        bool ok = false;
        try
        {
            var client = _httpClientFactory.CreateClient();
            using var msg = new HttpRequestMessage(HttpMethod.Post, setting.ApiUrl)
            { Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json") };
            using var resp = await client.SendAsync(msg, ct);
            raw = await resp.Content.ReadAsStringAsync(ct);
            ok = resp.IsSuccessStatusCode;
            try
            {
                using var doc = JsonDocument.Parse(raw);
                invoiceNo = FindFbrInvoiceNumber(doc.RootElement);
            }
            catch { }
            if (!IsValidFbrInvoice(invoiceNo)) ok = false;
            if (invoiceNo.Length == 0) invoiceNo = "Not Found";
        }
        catch (Exception ex) { raw = ex.Message; ok = false; }

        await SaveFbrResultAsync(cn, hotelId, request.RegId, invoiceNo, ok ? "Posted" : "Failed", raw, ct);
        await InsertSystemLogAsync(cn, null, hotelId, userName, ip, $"(FBR Post),{request.RegId},{invoiceNo},{(ok ? "Posted" : "Failed")}", ct);
        if (!ok || !IsValidFbrInvoice(invoiceNo)) return CheckInOperationResult.Fail("FBR posting failed. " + ExtractApiError(raw, "No valid invoice number returned."));
        return CheckInOperationResult.Ok("FBR invoice posted successfully.", request.RegId, data: new { fbrInvoiceNo = invoiceNo, rawResponse = raw });
        }
        finally
        {
            if(fiscalLockAcquired && cn.State==ConnectionState.Open)
            {
                try
                {
                    await using var release=new SqlCommand(
                        "EXEC sys.sp_releaseapplock @Resource=@resource,@LockOwner='Session';",cn);
                    release.Parameters.Add("@resource",SqlDbType.NVarChar,255).Value=fiscalLockName;
                    await release.ExecuteNonQueryAsync(CancellationToken.None);
                }
                catch(Exception ex) { _logger.LogWarning(ex,"Fiscal lock release failed; SQL session disposal releases it."); }
            }
        }
    }

    // The WebForms response parser recognizes invoice keys in nested payloads.
    // Unlike the old substring fallback, this never treats arbitrary error text as an invoice.
    private static string FindFbrInvoiceNumber(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (property.Name.Equals("FBRInvoiceNumber", StringComparison.OrdinalIgnoreCase)
                    || property.Name.Equals("InvoiceNumber", StringComparison.OrdinalIgnoreCase)
                    || property.Name.Equals("InvoiceNo", StringComparison.OrdinalIgnoreCase)
                    || property.Name.Equals("fbr_invoice_no", StringComparison.OrdinalIgnoreCase)
                    || property.Name.Equals("invoice_number", StringComparison.OrdinalIgnoreCase))
                {
                    if (property.Value.ValueKind == JsonValueKind.String)
                        return property.Value.GetString()?.Trim() ?? string.Empty;
                    if (property.Value.ValueKind == JsonValueKind.Number)
                        return property.Value.ToString();
                }
            }
            foreach (var property in element.EnumerateObject())
            {
                var nested = FindFbrInvoiceNumber(property.Value);
                if (nested.Length > 0) return nested;
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                var nested = FindFbrInvoiceNumber(item);
                if (nested.Length > 0) return nested;
            }
        }
        return string.Empty;
    }

    // -----------------------------------------------------------------
    // Shared data access / legacy compatibility helpers
    // -----------------------------------------------------------------
    private sealed record HotelSettingsCacheEntry(DateTime ExpiresAtUtc, HotelSettingsSnapshot Snapshot);
    private sealed record PermissionCacheEntry(DateTime ExpiresAtUtc, PermissionState State);

    private sealed class HotelSettingsSnapshot
    {
        public string CurrencyCode { get; init; } = "GBP";
        public string Currency { get; init; } = "£";
        public string PropertyId { get; init; } = string.Empty;
        public bool IsMonthWise { get; init; }
        public bool IsCardPaymentEnabled { get; init; }
        public bool FbrEnabled { get; init; }
        public bool ShowSimulation { get; init; }
        public decimal GstPercent { get; init; }
        public decimal BedTaxPercent { get; init; }
        public decimal BankTransferTaxPercent { get; init; }
        public string TaxLabel { get; init; } = string.Empty;
        public bool HasGst { get; init; }
        public bool HasBedTax { get; init; }
        public bool TaxIncludedInRate { get; init; }
        public bool IsRoundTotal { get; init; }
        public bool IsStripeConfigured { get; init; }
        public bool IsCloverConfigured { get; init; }

        public static HotelSettingsSnapshot From(CheckInPageViewModel m) => new()
        {
            CurrencyCode = m.CurrencyCode, Currency = m.Currency, PropertyId = m.PropertyId,
            IsMonthWise = m.IsMonthWise, IsCardPaymentEnabled = m.IsCardPaymentEnabled,
            FbrEnabled = m.FbrEnabled, ShowSimulation = m.ShowSimulation, GstPercent = m.GstPercent,
            BedTaxPercent = m.BedTaxPercent, BankTransferTaxPercent = m.BankTransferTaxPercent,
            TaxLabel = m.TaxLabel, HasGst = m.HasGst, HasBedTax = m.HasBedTax,
            TaxIncludedInRate = m.TaxIncludedInRate, IsRoundTotal = m.IsRoundTotal,
            IsStripeConfigured = m.IsStripeConfigured, IsCloverConfigured = m.IsCloverConfigured
        };

        public void ApplyTo(CheckInPageViewModel m)
        {
            m.CurrencyCode = CurrencyCode; m.Currency = Currency; m.PropertyId = PropertyId;
            m.IsMonthWise = IsMonthWise; m.IsCardPaymentEnabled = IsCardPaymentEnabled;
            m.FbrEnabled = FbrEnabled; m.ShowSimulation = ShowSimulation; m.GstPercent = GstPercent;
            m.BedTaxPercent = BedTaxPercent; m.BankTransferTaxPercent = BankTransferTaxPercent;
            m.TaxLabel = TaxLabel; m.HasGst = HasGst; m.HasBedTax = HasBedTax;
            m.TaxIncludedInRate = TaxIncludedInRate; m.IsRoundTotal = IsRoundTotal;
            m.IsStripeConfigured = IsStripeConfigured; m.IsCloverConfigured = IsCloverConfigured;
        }
    }

    private async Task<T> WithOpenConnectionAsync<T>(Func<SqlConnection, Task<T>> work, CancellationToken ct)
    {
        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        return await work(cn);
    }

    private static void EnsureSession(string hotelId, string userId)
    {
        if (string.IsNullOrWhiteSpace(hotelId) || string.IsNullOrWhiteSpace(userId))
            throw new UnauthorizedAccessException("Your PMS session has expired. Please sign in again.");
    }

    private async Task LoadHotelSettingsAsync(SqlConnection cn, CheckInPageViewModel model, CancellationToken ct)
    {
        var key = model.HotelId?.Trim() ?? string.Empty;
        if (key.Length > 0 && HotelSettingsCache.TryGetValue(key, out var cached) && cached.ExpiresAtUtc > DateTime.UtcNow)
        {
            cached.Snapshot.ApplyTo(model);
            return;
        }

        await LoadHotelSettingsCoreAsync(cn, model, ct);
        if (key.Length > 0)
            HotelSettingsCache[key] = new HotelSettingsCacheEntry(DateTime.UtcNow.Add(HotelSettingsCacheTtl), HotelSettingsSnapshot.From(model));
    }

    private async Task<HotelSettingsSnapshot> GetHotelSettingsSnapshotAsync(
        SqlConnection cn, string hotelId, CancellationToken ct)
    {
        var key = hotelId?.Trim() ?? string.Empty;
        if (key.Length > 0 && HotelSettingsCache.TryGetValue(key, out var cached) && cached.ExpiresAtUtc > DateTime.UtcNow)
            return cached.Snapshot;

        var model = new CheckInPageViewModel { HotelId = hotelId };
        await LoadHotelSettingsCoreAsync(cn, model, ct);
        var snapshot = HotelSettingsSnapshot.From(model);
        if (key.Length > 0)
            HotelSettingsCache[key] = new HotelSettingsCacheEntry(DateTime.UtcNow.Add(HotelSettingsCacheTtl), snapshot);
        return snapshot;
    }

    private async Task LoadHotelSettingsCoreAsync(SqlConnection cn, CheckInPageViewModel model, CancellationToken ct)
    {
        try
        {
            await using var cmd = new SqlCommand(@"
SELECT TOP 1 * FROM dbo.HotelsSignUpTB WHERE hotel_id=@hotel;", cn);
            cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = model.HotelId;
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            if (await rd.ReadAsync(ct))
            {
                var currency = S(rd, "currency");
                model.CurrencyCode = NormalizeCurrencyCode(currency);
                model.Currency = NormalizeCurrencySymbol(currency, model.CurrencyCode);
                model.PropertyId = S(rd, "property_id");
                model.IsMonthWise = B(rd, "monthwise");
                model.IsCardPaymentEnabled = B(rd, "cardpayment");
                model.FbrEnabled = B(rd, "fbr_enabled");
                // Match Reservation.aspx WebForms exactly: simulation controls are
                // available only for the dedicated Stripe test hotel.
                model.ShowSimulation = string.Equals(
                    model.HotelId?.Trim(),
                    "638935275363396747",
                    StringComparison.OrdinalIgnoreCase);
            }
        }
        catch (SqlException ex) { _logger.LogDebug(ex, "Hotel settings could not be loaded for check-in."); }

        // The WebForms fiscal module uses enabled per-hotel integration routes.
        // The legacy HotelsSignUpTB.fbr_enabled flag is no longer authoritative.
        model.FbrEnabled = await FiscalIntegrationService.HasAnyEnabledIntegrationAsync(cn, model.HotelId, ct);
        var tax = await LoadTaxSettingsAsync(cn, model.HotelId, ct);
        model.GstPercent = tax.GstPercent;
        model.BedTaxPercent = tax.BedTaxPercent;
        model.BankTransferTaxPercent = tax.BankTransferTaxPercent;
        model.TaxLabel = tax.Label;
        model.HasGst = tax.GstPercent > 0m;
        model.HasBedTax = tax.BedTaxPercent > 0m;
        model.TaxIncludedInRate = tax.IncludeInRate;
        model.IsRoundTotal = await IsRoundTotalAsync(cn, model.HotelId, ct);
        try
        {
            await using var stripe = new SqlCommand("SELECT COUNT(*) FROM dbo.HotelStripeAccounts WHERE HotelId=@hotel AND ISNULL(AccessToken,'')<>'';", cn);
            stripe.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = model.HotelId;
            model.IsStripeConfigured = Convert.ToInt32(await stripe.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) > 0;
        }
        catch { model.IsStripeConfigured = false; }
        try
        {
            await using var clover = new SqlCommand("SELECT COUNT(*) FROM dbo.clovertb WHERE hotel_id=@hotel AND ISNULL(access_token,'')<>'';", cn);
            clover.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = model.HotelId;
            model.IsCloverConfigured = Convert.ToInt32(await clover.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) > 0;
        }
        catch { model.IsCloverConfigured = false; }
    }

    private sealed class PermissionState
    {
        public int MenuId { get; init; }
        public HashSet<string> Allowed { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> All { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool HasAction(string action)
        {
            if (MenuId <= 0) return true; // legacy: unmapped page keeps existing behaviour
            if (string.IsNullOrWhiteSpace(action)) return false;
            return !All.Contains(action) || Allowed.Contains(action);
        }
        // Unlike HasAction (legacy default-allow for missing actions), this
        // permission is intentionally explicit. Post-checkout editing MUST have
        // an active Edit Details After Checkout action assigned to this user for the Check-In menu.
        public bool HasExplicitAction(string action)
        {
            return MenuId > 0 && !string.IsNullOrWhiteSpace(action)
                && All.Contains(action) && Allowed.Contains(action);
        }
        public bool HasAny(params string[] aliases)
        {
            if (MenuId <= 0) return true;
            var configured = aliases.Where(x => !string.IsNullOrWhiteSpace(x) && All.Contains(x)).ToArray();
            return configured.Length == 0 || configured.Any(Allowed.Contains);
        }
    }

    private async Task<PermissionState> LoadPermissionsAsync(SqlConnection cn, string hotelId, string userId, CancellationToken ct)
    {
        var key = $"{hotelId?.Trim()}|{userId?.Trim()}";
        if (PermissionCache.TryGetValue(key, out var cached) && cached.ExpiresAtUtc > DateTime.UtcNow)
            return cached.State;

        var state = await LoadPermissionsCoreAsync(cn, hotelId, userId, ct);
        var financial = await CalendarFinancialPermissions.LoadAsync(cn, hotelId, userId, ct);
        state.All.Add("Refund");
        if (financial.CanRefund) state.Allowed.Add("Refund");
        else state.Allowed.Remove("Refund");
        PermissionCache[key] = new PermissionCacheEntry(DateTime.UtcNow.Add(PermissionCacheTtl), state);
        return state;
    }

    private async Task<PermissionState> LoadPermissionsCoreAsync(SqlConnection cn, string hotelId, string userId, CancellationToken ct)
    {
        var menuId = 0;
        try
        {
            await using var menu = new SqlCommand(@"
SELECT TOP (1) menu_id FROM dbo.AddMenuTB
WHERE ISNULL([show],1)=1
AND LOWER(REPLACE(REPLACE(ISNULL(page_name,''),'.aspx',''),' ','')) IN ('reservation','checkin','check-in')
ORDER BY CASE WHEN LOWER(ISNULL(page_name,''))='reservation.aspx' THEN 0 WHEN LOWER(ISNULL(page_name,''))='reservation' THEN 1 ELSE 2 END,menu_id;", cn);
            var v = await menu.ExecuteScalarAsync(ct);
            if (v != null && v != DBNull.Value) menuId = Convert.ToInt32(v, CultureInfo.InvariantCulture);
        }
        catch (SqlException ex) { _logger.LogDebug(ex, "Check-in menu permission mapping is unavailable."); }

        var state = new PermissionState { MenuId = menuId };
        if (menuId <= 0 || string.IsNullOrWhiteSpace(userId)) return state;
        try
        {
            await using var cmd = new SqlCommand(@"
SELECT pa.action_name,ISNULL(resolved.is_allowed,0) AS is_allowed
FROM dbo.PageActionsTB pa
OUTER APPLY
(
 SELECT TOP(1) uap.is_allowed
 FROM dbo.UserActionPermissionsTB uap
 WHERE uap.action_id=pa.action_id AND uap.menuid=pa.menuid AND ISNULL(uap.is_active,0)=1
 AND ((CONVERT(varchar(50),uap.hotel_id)=@hotel AND LOWER(LTRIM(RTRIM(ISNULL(uap.permission_for,''))))='hotel')
      OR (CONVERT(varchar(50),uap.user_id)=@user AND CONVERT(varchar(50),uap.hotel_id) IN (@hotel,'-1')))
 ORDER BY CASE
   WHEN CONVERT(varchar(50),uap.hotel_id)=@hotel AND CONVERT(varchar(50),uap.user_id)=@user
        AND LOWER(LTRIM(RTRIM(ISNULL(uap.permission_for,''))))<>'hotel' THEN 0
   WHEN CONVERT(varchar(50),uap.hotel_id)=@hotel AND LOWER(LTRIM(RTRIM(ISNULL(uap.permission_for,''))))='hotel' THEN 1
   WHEN CONVERT(varchar(50),uap.hotel_id)=@hotel AND CONVERT(varchar(50),uap.user_id)=@user THEN 2
   WHEN CONVERT(varchar(50),uap.hotel_id)='-1' AND CONVERT(varchar(50),uap.user_id)=@user THEN 3 ELSE 4 END,
   ISNULL(uap.updated_date,uap.created_date) DESC,uap.permission_id DESC
) resolved
WHERE pa.menuid=@menuid AND ISNULL(pa.is_active,0)=1;", cn);
            cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            cmd.Parameters.Add("@user", SqlDbType.VarChar, 50).Value = userId;
            cmd.Parameters.Add("@menuid", SqlDbType.Int).Value = menuId;
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            while (await rd.ReadAsync(ct))
            {
                var action = S(rd, "action_name");
                if (action.Length == 0) continue;
                state.All.Add(action);
                if (B(rd, "is_allowed")) state.Allowed.Add(action);
            }
        }
        catch (SqlException ex) { _logger.LogDebug(ex, "Check-in permissions could not be loaded."); }
        return state;
    }

    private static void ApplyPermissions(CheckInPageViewModel model, PermissionState p)
    {
        model.CanDeleteRoom = p.HasAction("DeleteRoom");
        model.CanDeleteAfterCheckIn = p.HasAction("DeleteAfterCheckIn");
        model.CanDeleteAfterCheckOut = p.HasAction("DeleteAfterCheckOut");
        model.CanUpdateRate = p.HasAction("UpdateRate");
        model.CanChangeRoom = p.HasAny("ChangeRoom", "ChangeReservationRoom", "btnChangeReservationRoom");
        model.CanRefund = p.HasAction("Refund");
        model.CanUndoCheckOut = p.HasExplicitAction("Undo Checkout");
        model.CanUpdateGuest = p.HasAction("btnUpdateGuest");
        model.CanEditCheckedOutGuest = p.HasExplicitAction("btnUpdateGuest") && p.HasExplicitAction("Edit Details After Checkout");
        model.CanAddCheckedOutService = model.CanEditCheckedOutGuest;
        model.CanCardPayment = p.HasAction("pdq_payment");
        model.HasBedTaxPermission = p.HasAny("bedtaxblock", "BedTax", "bedtax");
        model.HasGstPermission = p.HasAny("gsttaxblock", "GST", "VAT", "gst");
        model.HasDiscountPermission = p.HasAny("divdiscount", "Discount", "discount");
        model.AllowDirtyRoom = p.HasAction("AllowDirty");
    }

    private async Task<IReadOnlyList<LookupOption>> LoadSimpleLookupAsync(SqlConnection cn, string sql, string field, string hotelId, CancellationToken ct)
    {
        var list = new List<LookupOption>();
        try
        {
            await using var cmd = new SqlCommand(sql, cn);
            if (sql.Contains("@hotel", StringComparison.OrdinalIgnoreCase))
                cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            while (await rd.ReadAsync(ct))
            {
                var s = S(rd, field);
                if (s.Length > 0 && !list.Any(x => x.Value.Equals(s, StringComparison.OrdinalIgnoreCase)))
                    list.Add(new LookupOption { Value = s, Text = s });
            }
        }
        catch (SqlException ex) { _logger.LogDebug(ex, "Lookup {Field} could not be loaded.", field); }
        return list;
    }

    private async Task<IReadOnlyList<LookupOption>> LoadCountriesAsync(SqlConnection cn, CancellationToken ct)
    {
        var list = new List<LookupOption>();
        try
        {
            await using var cmd = new SqlCommand("SELECT CountryName FROM dbo.Countries ORDER BY CountryName", cn);
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            while (await rd.ReadAsync(ct))
            {
                var v = S(rd, "CountryName"); if (v.Length > 0) list.Add(new LookupOption { Value = v, Text = v });
            }
        }
        catch { }
        return list;
    }

    private async Task<IReadOnlyList<LookupOption>> GetCitiesInternalAsync(SqlConnection cn, string country, CancellationToken ct)
    {
        var list = new List<LookupOption>();
        if (string.IsNullOrWhiteSpace(country)) return list;
        foreach (var query in new[]
        {
            // Exact legacy WebForms source used by Reservation.aspx.cs.
            "SELECT city_name AS city FROM dbo.CitiesTB WHERE country_name=@country AND ISNULL(LTRIM(RTRIM(city_name)),'')<>'' ORDER BY city_name",
            // Backward-compatible fallbacks for installations that use the alternate table.
            "SELECT CityName AS city FROM dbo.Cities WHERE CountryName=@country ORDER BY CityName",
            "SELECT city AS city FROM dbo.Cities WHERE country=@country ORDER BY city"
        })
        {
            try
            {
                await using var cmd = new SqlCommand(query, cn);
                cmd.Parameters.Add("@country", SqlDbType.VarChar, 150).Value = country.Trim();
                await using var rd = await cmd.ExecuteReaderAsync(ct);
                while (await rd.ReadAsync(ct)) { var v = S(rd, "city"); if (v.Length > 0) list.Add(new LookupOption { Value = v, Text = v }); }
                if (list.Count > 0) break;
            }
            catch (SqlException) { }
        }
        return list;
    }

    private async Task<IReadOnlyList<LookupOption>> LoadRoomCategoriesAsync(SqlConnection cn, string hotelId, CancellationToken ct)
    {
        var list = new List<LookupOption>();

        // Reservation.aspx treats create_room as the authoritative room-category and
        // occupancy source. Load it first so Check-In uses the exact same Adults /
        // Children / Infants limits without another request when the category changes.
        try
        {
            await using var cmd = new SqlCommand(@"
SELECT
    CONVERT(varchar(100), localcategoryid) AS id,
    description AS name,
    MAX(ISNULL(TRY_CONVERT(int,Adult_Spaces),0)) AS AdultLimit,
    MAX(ISNULL(TRY_CONVERT(int,Children_Spaces),0)) AS ChildLimit,
    MAX(ISNULL(TRY_CONVERT(int,Cot_Spaces),0)) AS InfantLimit
FROM dbo.create_room
WHERE hotel_id=@hotel AND category='Room Rent'
GROUP BY localcategoryid, description
ORDER BY description;", cn);
            cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            while (await rd.ReadAsync(ct))
            {
                var id = S(rd, "id");
                var name = S(rd, "name");
                if (name.Length == 0 || list.Any(x => x.Text.Equals(name, StringComparison.OrdinalIgnoreCase)))
                    continue;
                list.Add(new LookupOption
                {
                    Value = id.Length > 0 ? id : name,
                    Text = name,
                    AdultLimit = Math.Max(0, I(rd, "AdultLimit")),
                    ChildLimit = Math.Max(0, I(rd, "ChildLimit")),
                    InfantLimit = Math.Max(0, I(rd, "InfantLimit")),
                    HasOccupancySettings = true
                });
            }
        }
        catch (SqlException ex)
        {
            _logger.LogDebug(ex, "create_room room categories could not be loaded for {HotelId}.", hotelId);
            list.Clear();
        }

        if (list.Count > 0) return list;

        // Legacy fallbacks keep the existing page usable on older properties. Occupancy
        // remains unconfigured so the server will not silently allow an unsafe capacity.
        foreach (var query in new[]
        {
            "SELECT DISTINCT localcategoryid AS id,category AS name FROM dbo.RoomCategoriesTB WHERE hotel_id=@hotel ORDER BY category",
            "SELECT DISTINCT category_id AS id,room_category AS name FROM dbo.RoomsTB WHERE Hotel_id=@hotel ORDER BY room_category"
        })
        {
            try
            {
                await using var cmd = new SqlCommand(query, cn);
                cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                await using var rd = await cmd.ExecuteReaderAsync(ct);
                while (await rd.ReadAsync(ct))
                {
                    var id = S(rd, "id");
                    var name = S(rd, "name");
                    if (name.Length > 0 && !list.Any(x => x.Text.Equals(name, StringComparison.OrdinalIgnoreCase)))
                        list.Add(new LookupOption { Value = id.Length > 0 ? id : name, Text = name });
                }
                if (list.Count > 0) break;
            }
            catch (SqlException)
            {
                list.Clear();
            }
        }
        return list;
    }

    private async Task<IReadOnlyList<LookupOption>> LoadPromoCodesAsync(SqlConnection cn, string hotelId, CancellationToken ct)
    {
        var list = new List<LookupOption>();
        try
        {
            await using var cmd = new SqlCommand(@"
SELECT DISTINCT Discount_code,ISNULL(discount_code_percentage,0) pct FROM dbo.Category_plan
WHERE hotel_id=@hotel AND NULLIF(LTRIM(RTRIM(ISNULL(Discount_code,''))),'') IS NOT NULL ORDER BY Discount_code;", cn);
            cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            while (await rd.ReadAsync(ct)) { var v=S(rd,"Discount_code"); list.Add(new LookupOption{Value=v,Text=v,Amount=M(rd,"pct")}); }
        }
        catch { }
        return list;
    }

    private async Task<IReadOnlyList<LookupOption>> LoadStripeReadersAsync(SqlConnection cn, string hotelId, CancellationToken ct)
    {
        var list = new List<LookupOption>();
        try
        {
            await using var cmd = new SqlCommand("SELECT ReaderId,DisplayName FROM dbo.StripeReaders WHERE HotelId=@hotel ORDER BY DisplayName", cn);
            cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            while (await rd.ReadAsync(ct))
            {
                var id=S(rd,"ReaderId"); var name=S(rd,"DisplayName");
                if(id.Length>0) list.Add(new LookupOption{Value=id,Text=name.Length>0?name:id});
            }
        }
        catch { }
        return list;
    }

    private async Task LoadExistingAsync(SqlConnection cn, CheckInPageViewModel model, string lookup, PermissionState permission, CancellationToken ct)
    {
        // Search-result clicks always pass reg_id. Keep that normal path as a pure
        // hotel_id + reg_id seek. Prefer GuestInformationLogTB for an already checked-in
        // guest so Edit Check-in does not reload an older NewReservationsTB copy.
        // IMPORTANT: NewReservationsTB in the legacy PMS does not have visit_id, so never
        // reference s.visit_id when the source table is NewReservationsTB.
        var loaded = false;
        var preferGuestLog = false;
        try
        {
            await using var statusCmd = new SqlCommand(@"
SELECT TOP (1) ISNULL(res_status,'')
FROM dbo.payments
WHERE hotel_id=@hotel AND reg_id=@lookup AND LTRIM(RTRIM(ISNULL(descr,'')))='Room Rent'
ORDER BY CASE WHEN LOWER(LTRIM(RTRIM(ISNULL(res_status,''))))='check in' THEN 0
              WHEN LOWER(LTRIM(RTRIM(ISNULL(res_status,''))))='check out' THEN 1
              ELSE 2 END, ID DESC;", cn) { CommandTimeout = 4 };
            statusCmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = model.HotelId;
            statusCmd.Parameters.Add("@lookup", SqlDbType.VarChar, 100).Value = lookup;
            var paymentStatus = Convert.ToString(await statusCmd.ExecuteScalarAsync(ct))?.Trim() ?? string.Empty;
            preferGuestLog = IsCheckIn(paymentStatus) || IsCheckedOut(paymentStatus);
        }
        catch (SqlException ex)
        {
            _logger.LogDebug(ex, "Unable to resolve preferred check-in source for {Lookup}.", lookup);
        }

        var sourceOrder = preferGuestLog
            ? new[] { "GuestInformationLogTB", "NewReservationsTB" }
            : new[] { "NewReservationsTB", "GuestInformationLogTB" };

        foreach (var source in sourceOrder)
        {
            var isNewReservation = source == "NewReservationsTB";
            var resolvedVisitSql = isNewReservation
                ? "COALESCE((SELECT TOP (1) NULLIF(LTRIM(RTRIM(CONVERT(varchar(50),g.visit_id))), '') FROM dbo.GuestInformationLogTB g WHERE g.hotel_id=s.hotel_id AND g.reg_id=s.reg_id ORDER BY g.ID DESC), CONVERT(varchar(50),s.ID), '')"
                : "ISNULL(NULLIF(LTRIM(RTRIM(CONVERT(varchar(50),s.visit_id))),''),'')";

            var sql = $@"
SELECT TOP (1)
       s.*,
       ResolvedVisitId = {resolvedVisitSql},
       ResolvedBookingSource = CASE
           WHEN sourceLookup.StatusIsSource = 1
                AND sourceLookup.AgencyIsSource = 0
                AND (sourceLookup.AgencyIsCompany = 1 OR NULLIF(LTRIM(RTRIM(ISNULL(s.Agency,''))),'') IS NULL)
           THEN s.Status ELSE s.Agency END,
       ResolvedCompany = CASE
           WHEN sourceLookup.StatusIsSource = 1
                AND sourceLookup.AgencyIsSource = 0
                AND (sourceLookup.AgencyIsCompany = 1 OR NULLIF(LTRIM(RTRIM(ISNULL(s.Agency,''))),'') IS NULL)
           THEN s.Agency ELSE s.Status END,
       span.amin,
       span.dmax
FROM dbo.{source} s
-- Correct schema: Agency is the booking source; Status holds the company selection
-- used by the Check-In guest editor. Older Check-In builds wrote them in reverse.
-- Repair those old rows for display only when source/company lookup data confirms it.
OUTER APPLY
(
    SELECT
       AgencyIsSource = CASE WHEN EXISTS
         (SELECT 1 FROM dbo.SourceTB st
          WHERE st.hotel_id=s.hotel_id
            AND LOWER(LTRIM(RTRIM(st.source)))=LOWER(LTRIM(RTRIM(ISNULL(s.Agency,''))))) THEN 1 ELSE 0 END,
       StatusIsSource = CASE WHEN EXISTS
         (SELECT 1 FROM dbo.SourceTB st
          WHERE st.hotel_id=s.hotel_id
            AND LOWER(LTRIM(RTRIM(st.source)))=LOWER(LTRIM(RTRIM(ISNULL(s.Status,''))))) THEN 1 ELSE 0 END,
       AgencyIsCompany = CASE WHEN EXISTS
         (SELECT 1 FROM dbo.CompaniesTB co
          WHERE co.hotel_id=s.hotel_id
            AND LOWER(LTRIM(RTRIM(co.company)))=LOWER(LTRIM(RTRIM(ISNULL(s.Agency,''))))) THEN 1 ELSE 0 END
) sourceLookup
OUTER APPLY
(
    SELECT
        MIN(COALESCE(TRY_CONVERT(date,p.ArrivalDate,110),TRY_CONVERT(date,p.ArrivalDate,23),TRY_CONVERT(date,p.ArrivalDate,101),TRY_CONVERT(date,p.ArrivalDate,103),TRY_CONVERT(date,p.ArrivalDate))) amin,
        MAX(COALESCE(TRY_CONVERT(date,p.DepartureDate,110),TRY_CONVERT(date,p.DepartureDate,23),TRY_CONVERT(date,p.DepartureDate,101),TRY_CONVERT(date,p.DepartureDate,103),TRY_CONVERT(date,p.DepartureDate))) dmax
    FROM dbo.payments p
    WHERE p.hotel_id=s.hotel_id
      AND p.reg_id=s.reg_id
      AND LTRIM(RTRIM(ISNULL(p.descr,'')))='Room Rent'
) span
WHERE s.hotel_id=@hotel AND s.reg_id=@lookup
ORDER BY s.ID DESC;";

            try
            {
                await using var cmd = new SqlCommand(sql, cn) { CommandTimeout = 6 };
                cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = model.HotelId;
                cmd.Parameters.Add("@lookup", SqlDbType.VarChar, 100).Value = lookup;
                await using var rd = await cmd.ExecuteReaderAsync(ct);
                if (!await rd.ReadAsync(ct)) continue;

                var reg = S(rd, "reg_id");
                var g = new GuestCheckInInput
                {
                    RegId = reg,
                    VisitId = S(rd, "ResolvedVisitId"),
                    FirstName = S(rd, "GuestName"), LastName = S(rd, "LastName"),
                    Phone = S(rd, "PhoneNo"), Email = S(rd, "Email"), Address = S(rd, "Address"),
                    Country = S(rd, "Country"), City = S(rd, "City"),
                    PassportNo = isNewReservation ? S(rd, "visa") : S(rd, "VisaPassportNo"),
                    IdNumber = isNewReservation ? S(rd, "cnic") : S(rd, "CNIC"),
                    VatNo = S(rd, "vatno"),
                    ArrivalDate = DateAny(rd, "ArrivalDate") ?? model.HotelToday,
                    DepartureDate = DateAny(rd, isNewReservation ? "dept_date" : "DepartureDate") ?? model.HotelToday.AddDays(1),
                    ArrivalTime = NormalizeTime(S(rd, "ArrivalTime"), "12:00"),
                    DepartureTime = NormalizeTime(S(rd, "DepartureTime"), "12:00"),
                    Adults = Math.Max(1, isNewReservation ? I(rd, "number_of_adult") : I(rd, "NumberOfAdults")),
                    Children = Math.Max(0, isNewReservation ? I(rd, "number_of_minor") : I(rd, "NumberOfMinors")),
                    Company = S(rd, "ResolvedCompany"), Source = S(rd, "ResolvedBookingSource"), Notes = S(rd, "notes"),
                    Reason = S(rd, "reason"), CouncilId = S(rd, "council_id"),
                    ReservationType = S(rd, "reservtype"), BookingId = S(rd, "Bookid"), GroupName = S(rd, "groupname"),
                    RoomCategory = S(rd, "room_category"), RoomNo = S(rd, "room_no"),
                    AdvancePaid = M(rd, "advancepaid"), Complementary = S(rd, "Complementary").Equals("Yes", StringComparison.OrdinalIgnoreCase) || B(rd, "Complementary")
                };

                if (string.IsNullOrWhiteSpace(g.ReservationType)) g.ReservationType = "Individual";

                // ApplyPaymentStayRangeToMainDates parity, now from the same SQL round trip
                // as the guest row rather than a second payments query.
                var paymentArrival = DateAny(rd, "amin");
                var paymentDeparture = DateAny(rd, "dmax");
                if (!IsCheckedOut(S(rd, "res_status")) &&
                    paymentArrival.HasValue && paymentDeparture.HasValue &&
                    paymentDeparture.Value.Date > paymentArrival.Value.Date)
                {
                    g.ArrivalDate = paymentArrival.Value.Date;
                    g.DepartureDate = paymentDeparture.Value.Date;
                }

                model.ReservationId = reg;
                model.VisitId = g.VisitId;
                model.ReservationStatus = S(rd, "res_status");
                model.ReservationType = g.ReservationType;
                model.ReservationDateMode = IsSingleReservationType(g.ReservationType) ? "single" : "groupDifferent";
                model.BookingId = g.BookingId;
                model.GroupName = g.GroupName;
                model.Guest = g;
                model.CanEditDates = IsReservation(model.ReservationStatus) || IsCheckIn(model.ReservationStatus);
                model.CanExtendReservation = model.CanEditDates;
                loaded = true;
                break;
            }
            catch (SqlException ex)
            {
                _logger.LogDebug(ex, "Existing booking lookup in {Table} failed.", source);
            }
        }

        if (!loaded && int.TryParse(lookup, NumberStyles.Integer, CultureInfo.InvariantCulture, out var rowId))
        {
            // Direct links may still contain a legacy table row ID. Resolve it only after the
            // normal reg_id path misses, so search-result clicks do not pay for this fallback.
            try
            {
                await using var map = new SqlCommand(@"
SELECT TOP (1) reg_id
FROM
(
    SELECT reg_id, 0 ord, ID rid FROM dbo.NewReservationsTB WHERE hotel_id=@hotel AND ID=@rowId
    UNION ALL
    SELECT reg_id, 1 ord, ID rid FROM dbo.GuestInformationLogTB WHERE hotel_id=@hotel AND ID=@rowId
) x
WHERE ISNULL(LTRIM(RTRIM(reg_id)),'')<>''
ORDER BY ord, rid DESC;", cn) { CommandTimeout = 4 };
                map.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = model.HotelId;
                map.Parameters.Add("@rowId", SqlDbType.Int).Value = rowId;
                var mapped = Convert.ToString(await map.ExecuteScalarAsync(ct))?.Trim();
                if (!string.IsNullOrWhiteSpace(mapped) && !mapped.Equals(lookup, StringComparison.OrdinalIgnoreCase))
                    await LoadExistingAsync(cn, model, mapped, permission, ct);
            }
            catch (SqlException ex)
            {
                _logger.LogDebug(ex, "Legacy reservation row-ID mapping failed for {Lookup}.", lookup);
            }
        }
    }

    private async Task<IReadOnlyList<CheckInChargeRow>> LoadChargesAsync(SqlConnection cn, string hotelId, string regId, PermissionState p, CancellationToken ct)
    {
        var list = new List<CheckInChargeRow>();
        await using var cmd = new SqlCommand(@"
SELECT ID,res_status,descr,[Type],category_id,deductioninfo,VoucherNumber,room_no,room_adults,room_children,room_infants,
       rateplan,rateplanname,guestname,ArrivalDate,DepartureDate,Rate,Charge,discount,GST,Bed,Nights,totalamount
FROM dbo.payments
WHERE hotel_id=@hotel AND reg_id=@reg
ORDER BY ID;", cn) { CommandTimeout = 6 };
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
        try
        {
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            while (await rd.ReadAsync(ct))
            {
                var status = S(rd, "res_status");
                var descr = S(rd, "descr");
                var room = S(rd, "room_no");
                var row = new CheckInChargeRow
                {
                    Id = I(rd, "ID"), Description = descr, Category = S(rd, "Type"), CategoryId = S(rd, "category_id"), TypeValue = S(rd, "Type"),
                    DeductionInfo = S(rd, "deductioninfo"), VoucherNumber = S(rd, "VoucherNumber"), RoomNo = room,
                    RoomAdults = I(rd, "room_adults"), RoomChildren = I(rd, "room_children"), RoomInfants = I(rd, "room_infants"),
                    RatePlanId = S(rd, "rateplan"), RatePlanName = S(rd, "rateplanname"),
                    GuestName = S(rd, "guestname"), ArrivalDate = DateAny(rd, "ArrivalDate"), DepartureDate = DateAny(rd, "DepartureDate"),
                    Rate = M(rd, "Rate"), Charge = M(rd, "Charge"), Discount = M(rd, "discount"), Gst = M(rd, "GST"), BedTax = M(rd, "Bed"),
                    Nights = M(rd, "Nights"), TotalAmount = M(rd, "totalamount"), ReservationStatus = status,
                    CanSelectForCheckIn = descr.Equals("Room Rent", StringComparison.OrdinalIgnoreCase) && IsReservation(status),
                    SelectedForCheckIn = descr.Equals("Room Rent", StringComparison.OrdinalIgnoreCase) && IsReservation(status),
                    CanEditRate = p.HasAction("UpdateRate") && !IsCheckedOut(status),
                    CanEditDiscount = CanEditRoomDiscount(p, descr, status),
                    // WebForms parity: Change Reservation Room is exposed only for
                    // Room Rent rows that are still in Reservation status.
                    CanChangeRoom = p.HasAny("ChangeRoom", "ChangeReservationRoom", "btnChangeReservationRoom")
                        && descr.Equals("Room Rent", StringComparison.OrdinalIgnoreCase)
                        && room.Length > 0
                        && IsReservation(status)
                };
                row.CanDelete = !IsCheckedOut(status) && p.HasAction("DeleteRoom") && CanDeleteByStatus(p, status);
                row.DeleteLockTitle = row.CanDelete ? string.Empty : DeleteLockTitle(p, status);
                list.Add(row);
            }
        }
        catch (SqlException ex) { _logger.LogError(ex, "Charge grid failed for {RegId}.", regId); }
        return list;
    }

    private async Task<IReadOnlyList<CheckInPaymentLogRow>> LoadPaymentLogAsync(SqlConnection cn, string hotelId, string regId, PermissionState p, CancellationToken ct)
    {
        var list = new List<CheckInPaymentLogRow>();
        try
        {
            // Load the reservation payment rows once. Refund matching is intentionally done in
            // memory below; the previous SQL used several correlated subqueries for every row,
            // which became expensive as PaymentsLogTB grew.
            await using var cmd = new SqlCommand(@"
SELECT id,currentdate,paid_amount,payment_method,receipturl,PaymentId,chargeid,RefundId,externalrefundid,
       status,systemUser,ipAddress,systemName
FROM dbo.PaymentsLogTB
WHERE hotel_id=@hotel AND reg_id=@reg
ORDER BY id DESC;", cn) { CommandTimeout = 6 };
            cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;

            await using (var rd = await cmd.ExecuteReaderAsync(ct))
            {
                while (await rd.ReadAsync(ct))
                {
                    list.Add(new CheckInPaymentLogRow
                    {
                        Id = I(rd, "id"),
                        Date = DateAny(rd, "currentdate"),
                        Amount = M(rd, "paid_amount"),
                        Method = S(rd, "payment_method"),
                        Receipt = S(rd, "receipturl"),
                        PaymentId = S(rd, "PaymentId"),
                        ChargeId = S(rd, "chargeid"),
                        RefundId = S(rd, "RefundId"),
                        ExternalRefundId = S(rd, "externalrefundid"),
                        Status = S(rd, "status"),
                        UserName = S(rd, "systemUser"),
                        IpAddress = S(rd, "ipAddress"),
                        SystemName = S(rd, "systemName"),
                        CanRefund = false
                    });
                }
            }

            if (!p.HasAction("Refund") || list.Count == 0)
                return list;

            var refunds = list.Where(x => x.Amount < 0m).ToArray();
            foreach (var row in list)
            {
                if (row.Amount <= 0m)
                {
                    row.CanRefund = false;
                    row.RemainingRefundable = 0m;
                    continue;
                }

                // Do not require provider IDs just to expose Refund. Manual payment
                // methods have no Stripe/Clover identifiers but are still refundable.
                var targetId = row.Id.ToString(CultureInfo.InvariantCulture);
                var hasExplicitLink = false;
                decimal alreadyRefunded = 0m;

                // Preferred legacy link: refund.externalrefundid -> original payment-log ID.
                foreach (var refund in refunds)
                {
                    if (refund.Id == row.Id) continue;
                    if (!string.Equals((refund.ExternalRefundId ?? string.Empty).Trim(), targetId, StringComparison.OrdinalIgnoreCase))
                        continue;
                    hasExplicitLink = true;
                    alreadyRefunded += Math.Abs(refund.Amount);
                }

                // Legacy fallback when there is no explicit target link. Count each matching
                // refund row once even when both provider identifiers happen to match.
                if (!hasExplicitLink)
                {
                    alreadyRefunded = 0m;
                    foreach (var refund in refunds)
                    {
                        if (refund.Id == row.Id) continue;
                        // Provider identifiers are a safe legacy fallback. Manual
                        // payments have neither identifier, so do not match them to
                        // unrelated refund rows merely because RefundId is populated.
                        // Manual refunds are linked to the exact original log row by
                        // externalrefundid when the refund is created.
                        var matches =
                            (!string.IsNullOrWhiteSpace(row.PaymentId) && string.Equals(refund.PaymentId, row.PaymentId, StringComparison.OrdinalIgnoreCase)) ||
                            (!string.IsNullOrWhiteSpace(row.ChargeId) && string.Equals(refund.ChargeId, row.ChargeId, StringComparison.OrdinalIgnoreCase));
                        if (matches) alreadyRefunded += Math.Abs(refund.Amount);
                    }
                }

                row.RemainingRefundable = Math.Max(0m, Math.Abs(row.Amount) - alreadyRefunded);
                row.CanRefund = row.RemainingRefundable > 0.005m;
            }
        }
        catch (SqlException ex)
        {
            _logger.LogDebug(ex, "Fast payment log query failed; using compatibility path.");
            return await LoadPaymentLogLegacyAsync(cn, hotelId, regId, p, ct);
        }
        return list;
    }

    private async Task<IReadOnlyList<CheckInPaymentLogRow>> LoadPaymentLogLegacyAsync(SqlConnection cn, string hotelId, string regId, PermissionState p, CancellationToken ct)
    {
        var list = new List<CheckInPaymentLogRow>();
        await using var cmd = new SqlCommand(@"
SELECT * FROM dbo.PaymentsLogTB WHERE hotel_id=@hotel AND reg_id=@reg ORDER BY id DESC;", cn);
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
        try
        {
            await using (var rd = await cmd.ExecuteReaderAsync(ct))
            {
                while (await rd.ReadAsync(ct))
                {
                    var amount = M(rd, "paid_amount");
                    list.Add(new CheckInPaymentLogRow
                    {
                        Id = I(rd, "id"), Date = DateAny(rd, "currentdate"), Amount = amount,
                        Method = S(rd, "payment_method"), Receipt = S(rd, "receipturl"), PaymentId = S(rd, "PaymentId"), ChargeId = S(rd, "chargeid"),
                        RefundId = S(rd, "RefundId"), ExternalRefundId = S(rd, "externalrefundid"), Status = S(rd, "status"), UserName = S(rd, "systemUser"),
                        IpAddress = S(rd, "ipAddress"), SystemName = S(rd, "systemName"), CanRefund = false
                    });
                }
            }

            foreach (var row in list)
            {
                if (!p.HasAction("Refund") || row.Amount <= 0m)
                {
                    row.CanRefund = false;
                    row.RemainingRefundable = 0m;
                    continue;
                }

                // Do not require provider IDs just to expose Refund. Manual payment
                // methods have no Stripe/Clover identifiers but are still refundable.
                var alreadyRefunded = await GetRefundedAmountAsync(cn, null, hotelId, regId, row.PaymentId, row.ChargeId, row.Id, ct);
                row.RemainingRefundable = Math.Max(0m, Math.Abs(row.Amount) - alreadyRefunded);
                row.CanRefund = row.RemainingRefundable > 0.005m;
            }
        }
        catch (SqlException ex) { _logger.LogDebug(ex, "Payment log could not be loaded."); }
        return list;
    }

    private async Task<IReadOnlyList<CheckInSecurityRow>> LoadSecurityLogAsync(SqlConnection cn, string hotelId, string regId, CancellationToken ct)
    {
        var list = new List<CheckInSecurityRow>();
        var terminalStatusById = new Dictionary<int, string>();

        try
        {
            await using var cmd = new SqlCommand(
                "SELECT * FROM dbo.RoomSecurityTB WHERE hotel_id=@hotel AND reg_id=@reg ORDER BY id ASC", cn);
            cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;

            await using var rd = await cmd.ExecuteReaderAsync(ct);
            decimal running = 0m;

            while (await rd.ReadAsync(ct))
            {
                var id = I(rd, "id");
                var raw = M(rd, "security");
                var status = S(rd, "status");
                var terminalStatus = S(rd, "terminal_status");

                // Legacy rows store refund/deduct as negative security values.
                if ((status.Equals("refund", StringComparison.OrdinalIgnoreCase) ||
                     status.StartsWith("deduct", StringComparison.OrdinalIgnoreCase)) && raw > 0)
                    raw = -raw;

                running += raw;

                var method = S(rd, "payment_method");
                var pi = S(rd, "payment_intent_id");
                var chargeId = S(rd, "charge_id");

                terminalStatusById[id] = terminalStatus;

                list.Add(new CheckInSecurityRow
                {
                    Id = id,
                    Date = DateAny(rd, "currentdate"),
                    Description = S(rd, "note"),
                    Method = method,
                    Last4 = S(rd, "last4"),
                    ReceiptUrl = S(rd, "receipt_url"),
                    Amount = status.Equals("Deposit", StringComparison.OrdinalIgnoreCase) || raw > 0
                        ? Math.Abs(raw)
                        : 0m,
                    Deducted = status.StartsWith("deduct", StringComparison.OrdinalIgnoreCase)
                        ? Math.Abs(raw)
                        : 0m,
                    Refunded = status.Equals("refund", StringComparison.OrdinalIgnoreCase)
                        ? Math.Abs(raw)
                        : 0m,
                    Balance = running,
                    PaymentIntentId = pi,
                    ChargeId = chargeId,
                    Status = status,

                    // IMPORTANT:
                    // The selected deposit row itself is marked terminal_status='settled'
                    // by SecurityMovementAsync. Use that exact row state first instead of
                    // guessing which cash deposit a later refund row belongs to.
                    CanSettle =
                        raw > 0m &&
                        status.Equals("Deposit", StringComparison.OrdinalIgnoreCase) &&
                        !IsClosedRoomSecurityStatus(terminalStatus)
                });
            }
        }
        catch (SqlException ex)
        {
            _logger.LogDebug(ex, "Room security log could not be loaded.");
        }

        // Card/PDQ compatibility fallback:
        // Older records may not have terminal_status populated. Pair their later
        // movements by PaymentIntentId/ChargeId as before.
        for (var i = 0; i < list.Count; i++)
        {
            var deposit = list[i];
            if (!deposit.CanSettle) continue;

            var terminalStatus = terminalStatusById.TryGetValue(deposit.Id, out var ts)
                ? ts
                : string.Empty;

            // If terminal_status is populated, it is the authoritative state for
            // this exact deposit. Only blank legacy records need inference.
            if (!string.IsNullOrWhiteSpace(terminalStatus))
                continue;

            // Manual card entries are offline deposits, not provider holds.
            var isCardDeposit = IsProviderSecurityRow(deposit);

            if (!isCardDeposit) continue;

            var settled = list.Skip(i + 1)
                .Where(x =>
                    (!string.IsNullOrWhiteSpace(deposit.PaymentIntentId) &&
                     string.Equals(x.PaymentIntentId, deposit.PaymentIntentId, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrWhiteSpace(deposit.ChargeId) &&
                     string.Equals(x.ChargeId, deposit.ChargeId, StringComparison.OrdinalIgnoreCase)))
                .Sum(x => x.Refunded + x.Deducted);

            if (settled + 0.005m >= deposit.Amount)
                deposit.CanSettle = false;
        }

        // Cash compatibility fallback:
        // For current schemas, terminal_status identifies the exact cash deposit that
        // was settled, so do NOT let its refund row accidentally consume another cash
        // deposit. Only any unmatched legacy settlement amount is applied by LIFO.
        decimal cashSettlementPool = list
            .Where(x => !IsProviderSecurityRow(x))
            .Sum(x => x.Refunded + x.Deducted);

        var explicitlyClosedCashAmount = list
            .Where(x =>
                x.Amount > 0m &&
                !IsProviderSecurityRow(x) &&
                terminalStatusById.TryGetValue(x.Id, out var ts) &&
                IsClosedRoomSecurityStatus(ts))
            .Sum(x => x.Amount);

        cashSettlementPool = Math.Max(0m, cashSettlementPool - explicitlyClosedCashAmount);

        if (cashSettlementPool > 0.005m)
        {
            for (var i = list.Count - 1; i >= 0 && cashSettlementPool > 0.005m; i--)
            {
                var row = list[i];
                if (IsProviderSecurityRow(row)) continue;
                if (!row.CanSettle || row.Amount <= 0m) continue;

                var terminalStatus = terminalStatusById.TryGetValue(row.Id, out var ts)
                    ? ts
                    : string.Empty;

                // A populated exact-row status belongs to the newer flow and must
                // never be reassigned by the legacy cash matching heuristic.
                if (!string.IsNullOrWhiteSpace(terminalStatus))
                    continue;

                if (cashSettlementPool + 0.005m >= row.Amount)
                {
                    row.CanSettle = false;
                    cashSettlementPool = Math.Max(0m, cashSettlementPool - row.Amount);
                }
                else
                {
                    // Partial legacy settlement. The old UI settles a deposit in one
                    // operation, so leave it available rather than hiding the wrong row.
                    cashSettlementPool = 0m;
                }
            }
        }

        return list;
    }

    private static bool IsProviderSecurityRow(CheckInSecurityRow row)
    {
        if (row == null) return false;
        if (!string.IsNullOrWhiteSpace(row.PaymentIntentId) || !string.IsNullOrWhiteSpace(row.ChargeId))
            return true;

        // A configured manual method (including "Card" or "PDQ") does not
        // represent an authorization unless provider references were stored.
        // Retain compatibility with historic security hold labels.
        var method = (row.Method ?? string.Empty).Trim();
        return method.Equals("PDQ Hold", StringComparison.OrdinalIgnoreCase) ||
               method.Equals("Card Hold", StringComparison.OrdinalIgnoreCase) ||
               method.Equals("Card Pre-Authorization", StringComparison.OrdinalIgnoreCase) ||
               method.Equals("Card Preauthorization", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsClosedRoomSecurityStatus(string? status)
    {
        var value = (status ?? string.Empty).Trim().ToLowerInvariant();
        return value is "settled" or "canceled" or "cancelled" or "captured" or "released" or "refunded";
    }

    private async Task<IReadOnlyList<CheckInLaundryRow>> LoadLaundryAsync(SqlConnection cn, string hotelId, string regId, CancellationToken ct)
    {
        var list = new List<CheckInLaundryRow>();
        try
        {
            await using var cmd = new SqlCommand("SELECT * FROM dbo.LaundryTB WHERE hotel_id=@hotel AND reg_id=@reg AND status='1' ORDER BY id DESC", cn);
            cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId; cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            while (await rd.ReadAsync(ct))
                list.Add(new CheckInLaundryRow { Id=I(rd,"id"), Category=S(rd,"category"), Item=S(rd,"item"), Quantity=I(rd,"quantity"), Rate=M(rd,"rate"), Amount=M(rd,"totalamount") });
        }
        catch { }
        return list;
    }

    private async Task<IReadOnlyList<CheckInDiscountRow>> LoadDiscountsAsync(SqlConnection cn, string hotelId, string regId, CancellationToken ct)
    {
        var list = new List<CheckInDiscountRow>();
        try
        {
            await using var cmd = new SqlCommand("SELECT ID,Type,currentdate,totalamount FROM dbo.payments WHERE hotel_id=@hotel AND reg_id=@reg AND descr='Discount Code' ORDER BY ID DESC", cn);
            cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId; cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            while (await rd.ReadAsync(ct)) list.Add(new CheckInDiscountRow { Id=I(rd,"ID"), Code=S(rd,"Type"), Date=DateAny(rd,"currentdate"), Amount=Math.Abs(M(rd,"totalamount")) });
        }
        catch { }
        return list;
    }

    private async Task<CheckInTotals> LoadTotalsAsync(SqlConnection cn, string hotelId, string regId, bool roundTotal, CancellationToken ct)
        => await LoadTotalsAsync(cn, null, hotelId, regId, roundTotal, ct);

    private static async Task<decimal?> GetLatestPaymentUpdateRemainingAsync(
        SqlConnection cn, SqlTransaction? tx, string hotelId, string regId, CancellationToken ct)
    {
        await using var cmd = new SqlCommand(@"
SELECT TOP (1)
       TRY_CONVERT(decimal(18,2), remaining_amount)
FROM dbo.PaymentsUpdateTB
WHERE hotel_id=@hotel AND reg_id=@reg
ORDER BY id DESC;", cn, tx);
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;

        var raw = await cmd.ExecuteScalarAsync(ct);
        if (raw == null || raw == DBNull.Value) return null;

        if (raw is decimal value) return value;
        return decimal.TryParse(
            Convert.ToString(raw, CultureInfo.InvariantCulture),
            NumberStyles.Any,
            CultureInfo.InvariantCulture,
            out var parsed)
            ? parsed
            : null;
    }

    private async Task<CheckInTotals> LoadTotalsAsync(SqlConnection cn, SqlTransaction? tx, string hotelId, string regId, bool roundTotal, CancellationToken ct)
    {
        var totals = new CheckInTotals();
        try
        {
            // One round trip, with one aggregate scan per table. In particular payments is
            // scanned once for both GrandTotal and TaxTotal instead of twice.
            await using var cmd = new SqlCommand(@"
SELECT
    GrandTotal = CASE WHEN p.GrandTotal IS NULL
                 THEN COALESCE(pu.GrandTotal, closed.TotalAmount, 0)
                 ELSE p.GrandTotal END,
    TaxTotal = ISNULL(p.TaxTotal,0),
    PaidAmount = CASE WHEN p.GrandTotal IS NULL
                 THEN COALESCE(pu.PaidAmount, l.PaidAmount, 0)
                 ELSE ISNULL(l.PaidAmount,0) END,
    RoomSecurity = ISNULL(s.RoomSecurity,0),
    AdvancePaid = ISNULL(g.AdvancePaid,0),
    PaymentMethod = ISNULL(u.PaymentMethod,'')
FROM
(
    SELECT
        GrandTotal = SUM(ISNULL(TRY_CONVERT(decimal(18,2),totalamount),0)),
        TaxTotal = SUM(ISNULL(TRY_CONVERT(decimal(18,2),GST),0)+ISNULL(TRY_CONVERT(decimal(18,2),Bed),0))
    FROM dbo.payments
    WHERE hotel_id=@hotel AND reg_id=@reg
) p
CROSS JOIN
(
    SELECT PaidAmount = SUM(ISNULL(TRY_CONVERT(decimal(18,2),paid_amount),0))
    FROM dbo.PaymentsLogTB
    WHERE hotel_id=@hotel AND reg_id=@reg AND ISNULL(name,'')<>'Security Deduction'
) l
CROSS JOIN
(
    SELECT RoomSecurity = SUM(ISNULL(TRY_CONVERT(decimal(18,2),security),0))
    FROM dbo.RoomSecurityTB
    WHERE hotel_id=@hotel AND reg_id=@reg
) s
OUTER APPLY
(
    SELECT TOP (1) AdvancePaid = ISNULL(TRY_CONVERT(decimal(18,2),advancepaid),0)
    FROM dbo.GuestInformationLogTB
    WHERE hotel_id=@hotel AND reg_id=@reg
    ORDER BY ID DESC
) g
OUTER APPLY
(
    SELECT TOP (1) PaymentMethod = payment_method
    FROM dbo.PaymentsUpdateTB
    WHERE hotel_id=@hotel AND reg_id=@reg
    ORDER BY id DESC
) u
OUTER APPLY
(
    SELECT TOP (1)
        TRY_CONVERT(decimal(18,2), NULLIF(CONVERT(varchar(60),grand_total),'')) AS GrandTotal,
        TRY_CONVERT(decimal(18,2), NULLIF(CONVERT(varchar(60),paid_amount),'')) AS PaidAmount
    FROM dbo.PaymentsUpdateTB
    WHERE hotel_id=@hotel AND reg_id=@reg
    ORDER BY id DESC
) pu
OUTER APPLY
(
    SELECT TOP (1) d.TotalAmount
    FROM
    (
        SELECT 1 AS ord, TRY_CONVERT(decimal(18,2), NULLIF(CONVERT(varchar(60),total_amount),'')) AS TotalAmount
        FROM dbo.CancelledReservationsTB WHERE hotel_id=@hotel AND reg_id=@reg
        UNION ALL
        SELECT 2, TRY_CONVERT(decimal(18,2), NULLIF(CONVERT(varchar(60),total_amount),''))
        FROM dbo.NoShowTB WHERE hotel_id=@hotel AND reg_id=@reg
    ) d
    WHERE d.TotalAmount IS NOT NULL
    ORDER BY d.ord
) closed;", cn, tx)
            { CommandTimeout = 6 };
            cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            if (await rd.ReadAsync(ct))
            {
                totals.GrandTotal = M(rd, "GrandTotal");
                totals.TaxTotal = M(rd, "TaxTotal");
                totals.SubTotal = totals.GrandTotal - totals.TaxTotal;
                totals.PaidAmount = M(rd, "PaidAmount");
                totals.RoomSecurity = Math.Max(0m, M(rd, "RoomSecurity"));
                totals.AdvancePaid = M(rd, "AdvancePaid");
                totals.PaymentMethod = S(rd, "PaymentMethod");
            }
            if (roundTotal) totals.GrandTotal = Math.Round(totals.GrandTotal, 0, MidpointRounding.AwayFromZero);
            totals.Payable = totals.GrandTotal;
            totals.Remaining = Math.Round(totals.GrandTotal - totals.PaidAmount, 2);
        }
        catch (SqlException ex)
        {
            _logger.LogDebug(ex, "Optimized totals query failed; using compatibility path.");
            return await LoadTotalsLegacyAsync(cn, tx, hotelId, regId, roundTotal, ct);
        }
        var companyDebt=await CompanyLedgerPayments.DebtAsync(cn,tx,hotelId,regId,ct);
        if(companyDebt!=null)
        {
            totals.CompanyTransferred=companyDebt.Transferred;
            totals.Remaining=companyDebt.Warning==null?Math.Max(0m,companyDebt.Outstanding):0m;
            if(companyDebt.Warning==null && companyDebt.GuestPaid.HasValue)
                totals.PaidAmount=companyDebt.GuestPaid.Value;
        }
        return totals;
    }

    private async Task<CheckInTotals> LoadTotalsLegacyAsync(SqlConnection cn, SqlTransaction? tx, string hotelId, string regId, bool roundTotal, CancellationToken ct)
    {
        var totals = new CheckInTotals();
        try
        {
            await using (var cmd = new SqlCommand(@"
SELECT ISNULL(SUM(ISNULL(TRY_CONVERT(decimal(18,2),totalamount),0)),0) grand,
       ISNULL(SUM(ISNULL(TRY_CONVERT(decimal(18,2),GST),0)+ISNULL(TRY_CONVERT(decimal(18,2),Bed),0)),0) tax
FROM dbo.payments WHERE hotel_id=@hotel AND reg_id=@reg;", cn, tx))
            {
                cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId; cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
                await using var rd = await cmd.ExecuteReaderAsync(ct);
                if (await rd.ReadAsync(ct)) { totals.GrandTotal=M(rd,"grand"); totals.TaxTotal=M(rd,"tax"); totals.SubTotal=totals.GrandTotal-totals.TaxTotal; }
            }
            await using (var cmd = new SqlCommand(@"
SELECT ISNULL(SUM(ISNULL(TRY_CONVERT(decimal(18,2),paid_amount),0)),0) paid
FROM dbo.PaymentsLogTB WHERE hotel_id=@hotel AND reg_id=@reg AND ISNULL(name,'')<>'Security Deduction';", cn, tx))
            {
                cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId; cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
                totals.PaidAmount = DbDecimal(await cmd.ExecuteScalarAsync(ct));
            }
            totals.RoomSecurity = await GetRoomSecurityBalanceAsync(cn, tx, hotelId, regId, ct);
            try
            {
                await using var cmd = new SqlCommand("SELECT TOP 1 ISNULL(advancepaid,0) advancepaid FROM dbo.GuestInformationLogTB WHERE hotel_id=@hotel AND reg_id=@reg ORDER BY ID DESC", cn, tx);
                cmd.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotelId; cmd.Parameters.Add("@reg",SqlDbType.VarChar,50).Value=regId;
                totals.AdvancePaid = DbDecimal(await cmd.ExecuteScalarAsync(ct));
            }
            catch { }
            if (roundTotal) totals.GrandTotal = Math.Round(totals.GrandTotal, 0, MidpointRounding.AwayFromZero);
            totals.Payable = totals.GrandTotal;
            totals.Remaining = Math.Round(totals.GrandTotal - totals.PaidAmount, 2);
            try
            {
                await using var cmd = new SqlCommand("SELECT TOP 1 payment_method FROM dbo.PaymentsUpdateTB WHERE hotel_id=@hotel AND reg_id=@reg ORDER BY id DESC", cn, tx);
                cmd.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotelId; cmd.Parameters.Add("@reg",SqlDbType.VarChar,50).Value=regId;
                totals.PaymentMethod = Convert.ToString(await cmd.ExecuteScalarAsync(ct))?.Trim() ?? string.Empty;
            }
            catch { }
        }
        catch (SqlException ex) { _logger.LogDebug(ex, "Reservation totals could not be fully loaded."); }
        var companyDebt=await CompanyLedgerPayments.DebtAsync(cn,tx,hotelId,regId,ct);
        if(companyDebt!=null)
        {
            totals.CompanyTransferred=companyDebt.Transferred;
            totals.Remaining=companyDebt.Warning==null?Math.Max(0m,companyDebt.Outstanding):0m;
            if(companyDebt.Warning==null && companyDebt.GuestPaid.HasValue)
                totals.PaidAmount=companyDebt.GuestPaid.Value;
        }
        return totals;
    }

    // The drawer's charges can have a stale/mixed status (especially after partial
    // checkout).  Base this privileged action's visibility on actual checked-out
    // Room Rent rows, and on an uncached, explicitly ALLOWED action assignment.
    // A posted fiscal invoice is displayed as a disabled action with a reason.
    private async Task RefreshUndoCheckoutButtonAsync(
        SqlConnection cn, CheckInPageViewModel model, string hotelId,
        string userId, bool hasPostedFiscalInvoice, CancellationToken ct)
    {
        model.ShowUndoCheckOutAction = false;
        model.UndoCheckoutBlockedByFiscal = false;
        if (string.IsNullOrWhiteSpace(model.ReservationId)) return;

        var permission = await LoadPermissionsCoreAsync(cn, hotelId, userId, ct);
        model.CanUndoCheckOut = permission.HasExplicitAction("Undo Checkout");
        if (!model.CanUndoCheckOut) return;

        await using var cmd = new SqlCommand(@"
SELECT TOP (1) 1 FROM dbo.payments
WHERE hotel_id=@hotel AND reg_id=@reg
  AND LTRIM(RTRIM(ISNULL(descr,'')))='Room Rent'
  AND LOWER(REPLACE(REPLACE(LTRIM(RTRIM(ISNULL(res_status,''))),' ',''),'-',''))
      IN ('checkout','checkedout');", cn);
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = model.ReservationId;
        model.ShowUndoCheckOutAction = await cmd.ExecuteScalarAsync(ct) != null;
        model.UndoCheckoutBlockedByFiscal = model.ShowUndoCheckOutAction && hasPostedFiscalInvoice;
    }

    private static void ApplyCheckedOutReadOnly(CheckInPageViewModel model)
    {
        if (!IsCheckedOut(model.ReservationStatus)) return;

        // Date picker remains usable for one historical departure-date correction
        // when both explicit permissions are granted. Group/room dates stay locked.
        model.CanEditDates = model.CanEditCheckedOutGuest &&
            IsSingleReservationType(model.ReservationType) && !model.HasMixedRoomDates;
        model.CanExtendReservation = false;
        model.CanDeleteRoom = false;
        model.CanDeleteAfterCheckOut = false;
        model.CanUpdateRate = false;
        model.CanChangeRoom = false;
        // Edit Details After Checkout + Update Guest Info may edit guest/contact
        // fields and correct the DEPARTURE date after checkout. Rates, room
        // assignments, financial records, and checkout status stay protected.
        model.CanUpdateGuest = model.CanEditCheckedOutGuest;
        model.ShowCheckInAction = false;
        model.ShowUndoCheckInAction = false;
        model.ShowCheckOutAction = false;
        model.ShowUndoCheckOutAction = model.CanUndoCheckOut && model.Charges.Any(r =>
            r.Description.Equals("Room Rent", StringComparison.OrdinalIgnoreCase) && IsCheckedOut(r.ReservationStatus));

        foreach (var row in model.Charges ?? new List<CheckInChargeRow>())
        {
            row.CanSelectForCheckIn = false;
            row.SelectedForCheckIn = false;
            row.CanEditRate = false;
            row.CanEditDiscount = false;
            row.CanChangeRoom = false;
            row.CanDelete = false;
            row.DeleteLockTitle = "Checked-out stays are read-only.";
        }
    }

    private static void ApplyActionMenu(CheckInPageViewModel model)
    {
        if (IsCheckedOut(model.ReservationStatus))
        {
            ApplyCheckedOutReadOnly(model);
            return;
        }

        var hasPendingRoom = model.Charges.Any(x => x.CanSelectForCheckIn);
        model.ShowCheckInAction = IsReservation(model.ReservationStatus) || string.IsNullOrWhiteSpace(model.ReservationStatus) || hasPendingRoom;
        model.ShowUndoCheckInAction = IsCheckIn(model.ReservationStatus);
        model.ShowCheckOutAction = IsCheckIn(model.ReservationStatus);
        // A partially checked-out multi-room stay can still be checked in overall.
        model.ShowUndoCheckOutAction = model.CanUndoCheckOut && model.Charges.Any(r =>
            r.Description.Equals("Room Rent", StringComparison.OrdinalIgnoreCase) && IsCheckedOut(r.ReservationStatus));
        model.CanExtendReservation = IsReservation(model.ReservationStatus) || IsCheckIn(model.ReservationStatus);
    }

    // Fail closed when FBR/PRA posting data is unavailable. Checked-out financial
    // adjustments cannot bypass the issued-invoice check because of a SQL read failure.
    private static async Task<bool> HasIssuedFiscalInvoiceForChargeAsync(
        SqlConnection cn, SqlTransaction tx, string hotelId, string regId, CancellationToken ct)
    {
        await using var cmd = new SqlCommand(@"
SELECT CONVERT(nvarchar(100), fbr_invoice_no) AS InvoiceNo,
       CONVERT(nvarchar(30), fbr_post_status) AS PostStatus
FROM dbo.GuestInformationLogTB WITH (UPDLOCK, HOLDLOCK)
WHERE hotel_id=@hotel AND reg_id=@reg
UNION ALL
SELECT CONVERT(nvarchar(100), fbr_invoice_no), CONVERT(nvarchar(30), fbr_post_status)
FROM dbo.NewReservationsTB WITH (UPDLOCK, HOLDLOCK)
WHERE hotel_id=@hotel AND reg_id=@reg;", cn, tx);
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId.Trim();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var invoiceNumber = reader.IsDBNull(0) ? string.Empty : Convert.ToString(reader.GetValue(0));
            var postStatus = reader.IsDBNull(1) ? string.Empty : Convert.ToString(reader.GetValue(1));
            if (IsValidFbrInvoice(invoiceNumber) ||
                string.Equals(postStatus?.Trim(), "Posted", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private async Task<bool> HasValidFbrInvoiceAsync(SqlConnection cn, string hotelId, string regId, CancellationToken ct)
        => IsValidFbrInvoice(await GetExistingFbrInvoiceNoAsync(cn, hotelId, regId, ct));

    private static string ValidateGuest(GuestCheckInInput g)
    {
        if (string.IsNullOrWhiteSpace(g.FirstName)) return "Guest first name is required.";
        if (g.ArrivalDate == default) return "Arrival date is required.";
        if (g.DepartureDate == default) return "Departure date is required.";
        if (g.DepartureDate.Date <= g.ArrivalDate.Date) return "Departure date must be after arrival date.";
        if (g.Adults < 0 || g.Children < 0) return "Guest counts cannot be negative.";
        return string.Empty;
    }

    private static bool ContainsParentheses(string? value)
        => !string.IsNullOrWhiteSpace(value) && (value.Contains('(') || value.Contains(')'));

    private async Task<string> ResolveReservationRegIdAsync(SqlConnection cn, SqlTransaction tx, string hotelId, string lookup, CancellationToken ct)
    {
        await using var cmd = new SqlCommand(@"
SELECT TOP 1 reg_id FROM dbo.NewReservationsTB
WHERE hotel_id=@hotel AND (reg_id=@lookup OR ID=TRY_CONVERT(int,@lookup)) ORDER BY ID DESC;", cn, tx);
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@lookup", SqlDbType.VarChar, 100).Value = lookup;
        return Convert.ToString(await cmd.ExecuteScalarAsync(ct))?.Trim() ?? string.Empty;
    }

    private async Task<string> GetNextVisitIdAsync(SqlConnection cn, SqlTransaction tx, string hotelId, CancellationToken ct)
    {
        try
        {
            await using var cmd = new SqlCommand(@"
SELECT ISNULL(MAX(TRY_CONVERT(bigint,visit_id)),0)+1
FROM dbo.GuestInformationLogTB WHERE hotel_id=@hotel;", cn, tx);
            cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            var v = await cmd.ExecuteScalarAsync(ct);
            return Convert.ToInt64(v == DBNull.Value || v == null ? 1 : v, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
        }
        catch { return _hotelClock.GetHotelNow(hotelId).ToString("yyMMddHHmmss", CultureInfo.InvariantCulture); }
    }

    private async Task<int> UpsertGuestMasterAsync(
        SqlConnection cn, SqlTransaction tx, string hotelId, string userId, string userName, string ip,
        string regId, string visitId, GuestCheckInInput g, CancellationToken ct)
    {
        int customNo = 1;
        try
        {
            await using (var find = new SqlCommand(@"
SELECT TOP 1 ISNULL(customerno,1) FROM dbo.GuestInformation
WHERE hotel_id=@hotel AND (PhoneNo=@phone OR Email=@email) AND GuestName=@first AND LastName=@last ORDER BY id DESC;", cn, tx))
            {
                find.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                find.Parameters.Add("@phone", SqlDbType.VarChar, 100).Value = g.Phone ?? string.Empty;
                find.Parameters.Add("@email", SqlDbType.VarChar, 200).Value = g.Email ?? string.Empty;
                find.Parameters.Add("@first", SqlDbType.VarChar, 200).Value = g.FirstName;
                find.Parameters.Add("@last", SqlDbType.VarChar, 200).Value = g.LastName ?? string.Empty;
                var value = await find.ExecuteScalarAsync(ct);
                if (value != null && value != DBNull.Value) customNo = Math.Max(1, Convert.ToInt32(value, CultureInfo.InvariantCulture));
                else
                {
                    await using var next = new SqlCommand("SELECT ISNULL(MAX(TRY_CONVERT(int,customerno)),0)+1 FROM dbo.GuestInformation WHERE hotel_id=@hotel", cn, tx);
                    next.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                    customNo = Math.Max(1, Convert.ToInt32(await next.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture));
                }
            }

            await using var cmd = new SqlCommand(@"
IF EXISTS(SELECT 1 FROM dbo.GuestInformation WHERE hotel_id=@hotel AND (PhoneNo=@phone OR Email=@email) AND GuestName=@first AND LastName=@last)
BEGIN
 UPDATE dbo.GuestInformation SET customerno=@customerno,Address=@address,Country=@country,City=@city,CNIC=@cnic,VisaPassportNo=@passport,
 Email=@email,PhoneNo=@phone,Agency=@source,Status=@company,reg_id=@reg,visit_id=@visit,user_id=@user
 WHERE hotel_id=@hotel AND (PhoneNo=@phone OR Email=@email) AND GuestName=@first AND LastName=@last;
END
ELSE
BEGIN
 INSERT INTO dbo.GuestInformation(customerno,GuestName,LastName,Address,Country,City,CNIC,VisaPassportNo,Email,PhoneNo,Agency,Status,reg_id,hotel_id,council_id,user_id,visit_id,ipAddress,systemUser,systemName)
 VALUES(@customerno,@first,@last,@address,@country,@city,@cnic,@passport,@email,@phone,@source,@company,@reg,@hotel,@council,@user,@visit,@ip,@systemUser,@systemName);
END", cn, tx);
            cmd.Parameters.Add("@customerno", SqlDbType.Int).Value = customNo;
            cmd.Parameters.Add("@first", SqlDbType.VarChar, 200).Value = g.FirstName;
            cmd.Parameters.Add("@last", SqlDbType.VarChar, 200).Value = Db(g.LastName);
            cmd.Parameters.Add("@address", SqlDbType.VarChar, 500).Value = Db(g.Address);
            cmd.Parameters.Add("@country", SqlDbType.VarChar, 150).Value = Db(g.Country);
            cmd.Parameters.Add("@city", SqlDbType.VarChar, 150).Value = Db(g.City);
            cmd.Parameters.Add("@cnic", SqlDbType.VarChar, 100).Value = Db(g.IdNumber.Length > 0 ? g.IdNumber : g.VatNo);
            cmd.Parameters.Add("@passport", SqlDbType.VarChar, 100).Value = Db(g.PassportNo);
            cmd.Parameters.Add("@email", SqlDbType.VarChar, 200).Value = Db(g.Email);
            cmd.Parameters.Add("@phone", SqlDbType.VarChar, 100).Value = Db(g.Phone);
            cmd.Parameters.Add("@company", SqlDbType.VarChar, 200).Value = Db(g.Company);
            cmd.Parameters.Add("@source", SqlDbType.VarChar, 200).Value = Db(g.Source);
            cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
            cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            cmd.Parameters.Add("@council", SqlDbType.VarChar, 50).Value = Db(g.CouncilId);
            cmd.Parameters.Add("@user", SqlDbType.VarChar, 50).Value = userId;
            cmd.Parameters.Add("@visit", SqlDbType.VarChar, 50).Value = visitId;
            cmd.Parameters.Add("@ip", SqlDbType.VarChar, 64).Value = ip;
            cmd.Parameters.Add("@systemUser", SqlDbType.VarChar, 150).Value = userName;
            cmd.Parameters.Add("@systemName", SqlDbType.VarChar, 150).Value = Environment.MachineName;
            await cmd.ExecuteNonQueryAsync(ct);
        }
        catch (SqlException ex) { _logger.LogWarning(ex, "Guest master upsert failed."); throw; }
        return customNo;
    }

    private async Task CopyOrInsertGuestLogAsync(
        SqlConnection cn, SqlTransaction tx, string hotelId, string userId, string userName, string ip,
        string regId, string visitId, int customNo, GuestCheckInInput g, CancellationToken ct)
    {
        // If a reservation snapshot exists, retain fields that are not on the new HTML (channel/council/group/payment metadata).
        var hasNr = false;
        await using (var exists = new SqlCommand("SELECT COUNT(*) FROM dbo.NewReservationsTB WITH (UPDLOCK, HOLDLOCK) WHERE hotel_id=@hotel AND reg_id=@reg", cn, tx))
        {
            exists.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId; exists.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
            hasNr = Convert.ToInt32(await exists.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) > 0;
        }
        var already = await GuestLogExistsAsync(cn, tx, hotelId, regId, ct);
        if (already)
        {
            await using var update = new SqlCommand(@"
UPDATE dbo.GuestInformationLogTB SET ArrivalDate=@arrival,ArrivalTime=@arrivalTime,DepartureDate=@departure,DepartureTime=@departureTime,
 GuestName=@first,LastName=@last,Address=@address,Country=@country,City=@city,NumberOfAdults=@adults,NumberOfMinors=@minors,
 CNIC=@cnic,vatno=@vatno,VisaPassportNo=@passport,Email=@email,PhoneNo=@phone,Agency=@source,Status=@company,totalnights=@nights,
 council_id=@council,user_id=@user,visit_id=@visit,reason=@reason,notes=@notes,reservtype=@reservtype,Bookid=@bookid,groupname=@groupname
WHERE hotel_id=@hotel AND reg_id=@reg AND LTRIM(RTRIM(ISNULL(res_status,''))) IN ('reservation','check in','checked in','checkin');", cn, tx);
            AddGuestLogParameters(update, hotelId, userId, regId, visitId, customNo, userName, ip, g);
            await update.ExecuteNonQueryAsync(ct);
            return;
        }

        if (hasNr)
        {
            await using var copy = new SqlCommand(@"
INSERT INTO dbo.GuestInformationLogTB
(customerno,ArrivalDate,ArrivalTime,DepartureDate,DepartureTime,GuestName,LastName,Address,Country,City,NumberOfAdults,NumberOfMinors,CNIC,vatno,VisaPassportNo,Email,PhoneNo,
 Agency,Status,totalnights,reg_id,res_status,hotel_id,council_id,user_id,visit_id,ipAddress,systemUser,systemName,reason,room_no,shuffle_type,isupdateavailibilty,
 room_category,noofrooms,iscouncilreservationaccepted,rateplan_id,rateplanname,groupname,reservtype,maxadults,maxminors,billlist,notes,advance_paid,total_amount,payment_method,
 booking_id,is_virtual,paymentid,chargeid,receipturl,paymentstatus,paymessage,isguerentee,payduration,cetogory_id,Bookid,createdRole,Complementary)
SELECT TOP 1
 @customerno,@arrival,@arrivalTime,@departure,@departureTime,@first,@last,@address,@country,@city,@adults,@minors,@cnic,@vatno,@passport,@email,@phone,
 COALESCE(NULLIF(@source,''),NR.Agency),COALESCE(NULLIF(@company,''),NR.Status),@nights,@reg,'reservation',@hotel,COALESCE(NULLIF(@council,''),NR.council_id),@user,@visit,@ip,@systemUser,@systemName,
 COALESCE(NULLIF(@reason,''),NR.reason),NR.room_no,NR.shuffle_type,NR.isupdateavailibilty,NR.room_category,NR.noofrooms,NR.iscouncilreservationaccepted,NR.rateplan_id,NR.rateplanname,
 NR.groupname,COALESCE(NULLIF(@reservtype,''),NR.reservtype),NR.maxadults,NR.maxminors,NR.billlist,COALESCE(NULLIF(@notes,''),NR.notes),NR.advance_paid,NR.total_amount,NR.payment_method,
 NR.booking_id,NR.is_virtual,NR.paymentid,NR.chargeid,NR.receipturl,NR.paymentstatus,NR.paymessage,NR.isguerentee,NR.payduration,NR.cetogory_id,NR.Bookid,NR.createdRole,NR.Complementary
FROM dbo.NewReservationsTB NR WHERE NR.hotel_id=@hotel AND NR.reg_id=@reg ORDER BY NR.ID DESC;", cn, tx);
            AddGuestLogParameters(copy, hotelId, userId, regId, visitId, customNo, userName, ip, g);
            try { await copy.ExecuteNonQueryAsync(ct); return; }
            catch (SqlException ex) { _logger.LogDebug(ex, "Full reservation snapshot copy failed; using compatible insert."); }
        }

        // Keep the compatible insert for walk-ins and local reservations, but include
        // the channel booking_id whenever the original reservation has one.
        // Bookid is the OTA reference and must not be substituted for booking_id.
        const string guestColumns = @"
customerno,ArrivalDate,ArrivalTime,DepartureDate,DepartureTime,GuestName,LastName,Address,Country,City,NumberOfAdults,NumberOfMinors,CNIC,vatno,VisaPassportNo,Email,PhoneNo,
Agency,Status,totalnights,reg_id,res_status,hotel_id,council_id,user_id,visit_id,ipAddress,systemUser,systemName,reason,notes,reservtype,Bookid,groupname,Complementary";
        const string guestValues = @"
@customerno,@arrival,@arrivalTime,@departure,@departureTime,@first,@last,@address,@country,@city,@adults,@minors,@cnic,@vatno,@passport,@email,@phone,
@source,@company,@nights,@reg,'reservation',@hotel,@council,@user,@visit,@ip,@systemUser,@systemName,@reason,@notes,@reservtype,@bookid,@groupname,@complementary";

        // The SQL fragments above are constants; all guest input remains parameterized.
        await using var insert = new SqlCommand($@"
IF EXISTS (
    SELECT 1 FROM dbo.NewReservationsTB WITH (UPDLOCK, HOLDLOCK)
    WHERE hotel_id=@hotel AND reg_id=@reg
      AND NULLIF(LTRIM(RTRIM(CONVERT(nvarchar(max),booking_id))),N'') IS NOT NULL
)
BEGIN
    INSERT INTO dbo.GuestInformationLogTB ({guestColumns},booking_id)
    SELECT TOP (1) {guestValues},NR.booking_id
    FROM dbo.NewReservationsTB NR WITH (UPDLOCK, HOLDLOCK)
    WHERE NR.hotel_id=@hotel AND NR.reg_id=@reg
      AND NULLIF(LTRIM(RTRIM(CONVERT(nvarchar(max),NR.booking_id))),N'') IS NOT NULL
    ORDER BY NR.ID DESC;
END
ELSE
BEGIN
    INSERT INTO dbo.GuestInformationLogTB ({guestColumns})
    VALUES ({guestValues});
END;", cn, tx);
        AddGuestLogParameters(insert, hotelId, userId, regId, visitId, customNo, userName, ip, g);
        await insert.ExecuteNonQueryAsync(ct);
    }

    private static async Task PreserveBookingIdAndDeleteReservationAsync(
        SqlConnection cn, SqlTransaction tx, string hotelId, string regId, CancellationToken ct)
    {
        // Both Save Guest and direct Check-In must pass through here, including
        // the existing-guest-log path which does not run the reservation INSERT.
        // Hold the source reservation rows until the copy and deletion are committed.
        const string sql = @"
DECLARE @sourceBookingId nvarchar(max);

SELECT @sourceBookingId = MAX(
    CASE WHEN NULLIF(LTRIM(RTRIM(CONVERT(nvarchar(max),booking_id))),N'') IS NOT NULL
         THEN CONVERT(nvarchar(max),booking_id) END)
FROM dbo.NewReservationsTB WITH (UPDLOCK, HOLDLOCK)
WHERE hotel_id=@hotel AND reg_id=@reg;

IF @sourceBookingId IS NOT NULL
BEGIN
    -- Do not discard different external booking IDs under a single registration.
    IF EXISTS (
        SELECT 1 FROM dbo.NewReservationsTB
        WHERE hotel_id=@hotel AND reg_id=@reg
          AND NULLIF(LTRIM(RTRIM(CONVERT(nvarchar(max),booking_id))),N'') IS NOT NULL
          AND CONVERT(nvarchar(max),booking_id)<>@sourceBookingId
    )
    BEGIN
        THROW 51061, 'Multiple channel booking IDs found for this reservation. The original reservation has been retained.', 1;
    END;

    -- Backfill only missing IDs. Do not overwrite a different existing booking ID.
    UPDATE dbo.GuestInformationLogTB
    SET booking_id=@sourceBookingId
    WHERE hotel_id=@hotel AND reg_id=@reg
      AND LTRIM(RTRIM(ISNULL(res_status,''))) IN ('reservation','check in','checked in','checkin')
      AND NULLIF(LTRIM(RTRIM(CONVERT(nvarchar(max),booking_id))),N'') IS NULL;

    -- Validate before deleting the only source of this channel booking ID.
    IF NOT EXISTS (
        SELECT 1 FROM dbo.GuestInformationLogTB WITH (UPDLOCK, HOLDLOCK)
        WHERE hotel_id=@hotel AND reg_id=@reg
          AND LTRIM(RTRIM(ISNULL(res_status,''))) IN ('reservation','check in','checked in','checkin')
    ) OR EXISTS (
        SELECT 1 FROM dbo.GuestInformationLogTB WITH (UPDLOCK, HOLDLOCK)
        WHERE hotel_id=@hotel AND reg_id=@reg
          AND LTRIM(RTRIM(ISNULL(res_status,''))) IN ('reservation','check in','checked in','checkin')
          AND (NULLIF(LTRIM(RTRIM(CONVERT(nvarchar(max),booking_id))),N'') IS NULL
               OR CONVERT(nvarchar(max),booking_id)<>@sourceBookingId)
    )
    BEGIN
        THROW 51062, 'The original channel booking ID could not be preserved. The original reservation has been retained.', 1;
    END;
END;

-- Preserve the existing safe card metadata before the reservation snapshot is removed.
-- The Stripe webhook already uses card_number for last4. Never duplicate PAN/CVV.
-- Match the latest reservation to this hotel/reg and never mix different cards.
UPDATE g
SET
    card_number=CASE WHEN oldCard.Last4='' AND oldCard.EmptyNumber=1 AND srcCard.Last4<>'' THEN srcCard.Last4 ELSE g.card_number END,
    card_type=CASE WHEN oldCard.EmptyBrand=1 AND srcCard.Brand<>'' THEN srcCard.Brand ELSE g.card_type END,
    cardholder_name=CASE WHEN oldCard.EmptyHolder=1 AND srcCard.Holder<>'' THEN srcCard.Holder ELSE g.cardholder_name END,
    expiration_date=CASE WHEN oldCard.EmptyExpiry=1 AND srcCard.Expiry<>'' THEN srcCard.Expiry ELSE g.expiration_date END,
    pmid=CASE WHEN oldCard.EmptyMethod=1 AND srcCard.HasMethod=1 THEN nr.pmid ELSE g.pmid END,
    is_virtual=CASE WHEN LOWER(LTRIM(RTRIM(CONVERT(nvarchar(20),nr.is_virtual)))) IN ('true','1','yes') THEN nr.is_virtual ELSE g.is_virtual END
FROM dbo.GuestInformationLogTB g
CROSS JOIN (
    SELECT TOP(1) card_number,card_type,cardholder_name,expiration_date,pmid,is_virtual,booking_id
    FROM dbo.NewReservationsTB WITH (UPDLOCK,HOLDLOCK)
    WHERE hotel_id=@hotel AND reg_id=@reg ORDER BY ID DESC
) nr
CROSS APPLY (SELECT
    REPLACE(REPLACE(LTRIM(RTRIM(ISNULL(CONVERT(nvarchar(max),nr.card_number),''))),' ',''),'-','') AS SourcePan,
    REPLACE(REPLACE(LTRIM(RTRIM(ISNULL(CONVERT(nvarchar(max),g.card_number),''))),' ',''),'-','') AS TargetPan
) pan
CROSS APPLY (SELECT
    CASE WHEN (LEN(pan.SourcePan)=4 OR LEN(pan.SourcePan) BETWEEN 12 AND 19)
         AND pan.SourcePan COLLATE Latin1_General_100_BIN2 NOT LIKE '%[^0-9*Xx]%'
         AND RIGHT(pan.SourcePan,4) COLLATE Latin1_General_100_BIN2 NOT LIKE '%[^0-9]%'
         THEN RIGHT(pan.SourcePan,4) ELSE '' END AS Last4,
    CASE WHEN LOWER(LTRIM(RTRIM(CONVERT(nvarchar(50),nr.card_type)))) IN
      ('visa','mastercard','master card','amex','american express','discover','maestro','jcb','diners','unionpay')
      THEN LTRIM(RTRIM(CONVERT(nvarchar(50),nr.card_type))) ELSE '' END AS Brand,
    CASE WHEN LEN(CONVERT(nvarchar(max),nr.cardholder_name)) BETWEEN 1 AND 100
      AND CONVERT(nvarchar(max),nr.cardholder_name) NOT LIKE '%[0-9][0-9][0-9][0-9]%'
      AND LOWER(LTRIM(RTRIM(CONVERT(nvarchar(100),nr.cardholder_name)))) NOT IN ('n/a','na','not-available','null','none','unknown')
      THEN LTRIM(RTRIM(CONVERT(nvarchar(100),nr.cardholder_name))) ELSE '' END AS Holder,
    CASE WHEN LEN(LTRIM(RTRIM(CONVERT(nvarchar(max),nr.expiration_date)))) BETWEEN 4 AND 10
      AND LTRIM(RTRIM(CONVERT(nvarchar(max),nr.expiration_date))) COLLATE Latin1_General_100_BIN2 NOT LIKE '%[^0-9/-]%'
      THEN LTRIM(RTRIM(CONVERT(nvarchar(10),nr.expiration_date))) ELSE '' END AS Expiry,
    CASE WHEN LEFT(LTRIM(RTRIM(CONVERT(nvarchar(200),nr.pmid))),3)='pm_' AND LEN(LTRIM(RTRIM(CONVERT(nvarchar(200),nr.pmid))))>3 THEN 1 ELSE 0 END AS HasMethod
) srcCard
CROSS APPLY (SELECT
    CASE WHEN (LEN(pan.TargetPan)=4 OR LEN(pan.TargetPan) BETWEEN 12 AND 19)
      AND pan.TargetPan COLLATE Latin1_General_100_BIN2 NOT LIKE '%[^0-9*Xx]%'
      AND RIGHT(pan.TargetPan,4) COLLATE Latin1_General_100_BIN2 NOT LIKE '%[^0-9]%'
      THEN RIGHT(pan.TargetPan,4) ELSE '' END AS Last4,
    CASE WHEN LOWER(LTRIM(RTRIM(ISNULL(CONVERT(nvarchar(max),g.card_number),'')))) IN ('','n/a','na','not-available','null','none','unknown') THEN 1 ELSE 0 END AS EmptyNumber,
    CASE WHEN LOWER(LTRIM(RTRIM(ISNULL(CONVERT(nvarchar(max),g.card_type),'')))) IN ('','n/a','na','not-available','null','none','unknown') THEN 1 ELSE 0 END AS EmptyBrand,
    CASE WHEN LOWER(LTRIM(RTRIM(ISNULL(CONVERT(nvarchar(max),g.cardholder_name),'')))) IN ('','n/a','na','not-available','null','none','unknown') THEN 1 ELSE 0 END AS EmptyHolder,
    CASE WHEN LOWER(LTRIM(RTRIM(ISNULL(CONVERT(nvarchar(max),g.expiration_date),'')))) IN ('','n/a','na','not-available','null','none','unknown') THEN 1 ELSE 0 END AS EmptyExpiry,
    CASE WHEN LOWER(LTRIM(RTRIM(ISNULL(CONVERT(nvarchar(max),g.pmid),'')))) IN ('','n/a','na','not-available','null','none','unknown') THEN 1 ELSE 0 END AS EmptyMethod
) oldCard
WHERE g.hotel_id=@hotel AND g.reg_id=@reg
  AND LOWER(LTRIM(RTRIM(ISNULL(g.res_status,'')))) IN ('reservation','check in','checked in','checkin')
  AND (srcCard.Last4<>'' OR srcCard.HasMethod=1)
  AND (oldCard.EmptyNumber=1 OR (oldCard.Last4<>'' AND oldCard.Last4=srcCard.Last4)
       OR (srcCard.HasMethod=1 AND CONVERT(nvarchar(200),g.pmid)=CONVERT(nvarchar(200),nr.pmid)))
  AND (oldCard.EmptyMethod=1 OR (srcCard.HasMethod=1 AND CONVERT(nvarchar(200),g.pmid)=CONVERT(nvarchar(200),nr.pmid))
       OR (srcCard.HasMethod=0 AND oldCard.Last4<>'' AND oldCard.Last4=srcCard.Last4))
  AND (oldCard.EmptyNumber=1 OR srcCard.Last4='' OR oldCard.Last4=srcCard.Last4);

DELETE FROM dbo.NewReservationsTB WHERE hotel_id=@hotel AND reg_id=@reg;";
        await using var cmd = new SqlCommand(sql, cn, tx);
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static void AddGuestLogParameters(SqlCommand cmd, string hotelId, string userId, string regId, string visitId, int customNo, string userName, string ip, GuestCheckInInput g)
    {
        cmd.Parameters.Add("@customerno", SqlDbType.Int).Value = customNo;
        cmd.Parameters.Add("@arrival", SqlDbType.VarChar, 50).Value = FmtLegacyDate(g.ArrivalDate);
        cmd.Parameters.Add("@arrivalTime", SqlDbType.VarChar, 50).Value = g.ArrivalTime ?? string.Empty;
        cmd.Parameters.Add("@departure", SqlDbType.VarChar, 50).Value = FmtLegacyDate(g.DepartureDate);
        cmd.Parameters.Add("@departureTime", SqlDbType.VarChar, 50).Value = g.DepartureTime ?? string.Empty;
        cmd.Parameters.Add("@first", SqlDbType.VarChar, 200).Value = g.FirstName;
        cmd.Parameters.Add("@last", SqlDbType.VarChar, 200).Value = Db(g.LastName);
        cmd.Parameters.Add("@address", SqlDbType.VarChar, 500).Value = Db(g.Address);
        cmd.Parameters.Add("@country", SqlDbType.VarChar, 150).Value = Db(g.Country);
        cmd.Parameters.Add("@city", SqlDbType.VarChar, 150).Value = Db(g.City);
        cmd.Parameters.Add("@adults", SqlDbType.Int).Value = g.Adults;
        cmd.Parameters.Add("@minors", SqlDbType.Int).Value = g.Children;
        cmd.Parameters.Add("@cnic", SqlDbType.VarChar, 100).Value = Db(g.IdNumber);
        cmd.Parameters.Add("@vatno", SqlDbType.VarChar, 100).Value = Db(g.VatNo);
        cmd.Parameters.Add("@passport", SqlDbType.VarChar, 100).Value = Db(g.PassportNo);
        cmd.Parameters.Add("@email", SqlDbType.VarChar, 200).Value = Db(g.Email);
        cmd.Parameters.Add("@phone", SqlDbType.VarChar, 100).Value = Db(g.Phone);
        cmd.Parameters.Add("@company", SqlDbType.VarChar, 200).Value = Db(g.Company);
        cmd.Parameters.Add("@source", SqlDbType.VarChar, 200).Value = Db(g.Source);
        cmd.Parameters.Add("@nights", SqlDbType.Int).Value = Math.Max(0, (g.DepartureDate.Date-g.ArrivalDate.Date).Days);
        cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@council", SqlDbType.VarChar, 50).Value = Db(g.CouncilId);
        cmd.Parameters.Add("@user", SqlDbType.VarChar, 50).Value = userId;
        cmd.Parameters.Add("@visit", SqlDbType.VarChar, 50).Value = visitId;
        cmd.Parameters.Add("@ip", SqlDbType.VarChar, 64).Value = ip;
        cmd.Parameters.Add("@systemUser", SqlDbType.VarChar, 150).Value = userName;
        cmd.Parameters.Add("@systemName", SqlDbType.VarChar, 150).Value = Environment.MachineName;
        cmd.Parameters.Add("@reason", SqlDbType.VarChar, 500).Value = Db(g.Reason);
        cmd.Parameters.Add("@notes", SqlDbType.VarChar, -1).Value = Db(g.Notes);
        cmd.Parameters.Add("@reservtype", SqlDbType.VarChar, 50).Value = Db(g.ReservationType.Length > 0 ? g.ReservationType : "Individual");
        cmd.Parameters.Add("@bookid", SqlDbType.VarChar, 100).Value = Db(g.BookingId);
        cmd.Parameters.Add("@groupname", SqlDbType.VarChar, 200).Value = Db(g.GroupName);
        cmd.Parameters.Add("@complementary", SqlDbType.VarChar, 20).Value = g.Complementary ? "Yes" : "No";
    }

    private static void AddGuestParameters(SqlCommand cmd, string hotelId, GuestCheckInInput g)
    {
        cmd.Parameters.Add("@arrival", SqlDbType.VarChar, 50).Value = FmtLegacyDate(g.ArrivalDate);
        cmd.Parameters.Add("@departure", SqlDbType.VarChar, 50).Value = FmtLegacyDate(g.DepartureDate);
        cmd.Parameters.Add("@arrivalTime", SqlDbType.VarChar, 50).Value = g.ArrivalTime ?? string.Empty;
        cmd.Parameters.Add("@departureTime", SqlDbType.VarChar, 50).Value = g.DepartureTime ?? string.Empty;
        cmd.Parameters.Add("@first", SqlDbType.VarChar, 200).Value = g.FirstName;
        cmd.Parameters.Add("@last", SqlDbType.VarChar, 200).Value = Db(g.LastName);
        cmd.Parameters.Add("@address", SqlDbType.VarChar, 500).Value = Db(g.Address);
        cmd.Parameters.Add("@country", SqlDbType.VarChar, 150).Value = Db(g.Country);
        cmd.Parameters.Add("@city", SqlDbType.VarChar, 150).Value = Db(g.City);
        cmd.Parameters.Add("@adults", SqlDbType.Int).Value = g.Adults;
        cmd.Parameters.Add("@minors", SqlDbType.Int).Value = g.Children;
        cmd.Parameters.Add("@cnic", SqlDbType.VarChar, 100).Value = Db(g.IdNumber);
        cmd.Parameters.Add("@vatno", SqlDbType.VarChar, 100).Value = Db(g.VatNo);
        cmd.Parameters.Add("@passport", SqlDbType.VarChar, 100).Value = Db(g.PassportNo);
        cmd.Parameters.Add("@email", SqlDbType.VarChar, 200).Value = Db(g.Email);
        cmd.Parameters.Add("@phone", SqlDbType.VarChar, 100).Value = Db(g.Phone);
        cmd.Parameters.Add("@company", SqlDbType.VarChar, 200).Value = Db(g.Company);
        cmd.Parameters.Add("@source", SqlDbType.VarChar, 200).Value = Db(g.Source);
        cmd.Parameters.Add("@notes", SqlDbType.VarChar, -1).Value = Db(g.Notes);
        cmd.Parameters.Add("@nights", SqlDbType.Int).Value = Math.Max(0,(g.DepartureDate.Date-g.ArrivalDate.Date).Days);
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = g.RegId;
    }

    private sealed class StayInfo { public DateTime? Arrival { get; set; } public DateTime? Departure { get; set; } }
    private sealed class DateChangeOutcome { public string CategoryId { get; set; } = string.Empty; }
    private sealed class DateChangeTaxChoice
    {
        public bool SelectionConfirmed { get; set; }
        public bool ApplyGst { get; set; }
        public bool ApplyBedTax { get; set; }
        public decimal GstPercent { get; set; }
        public decimal BedTaxPercent { get; set; }
    }
    private sealed class GuestSummary
    {
        public string Name { get; set; } = string.Empty; public string Phone { get; set; } = string.Empty; public string Email { get; set; } = string.Empty;
        public string Arrival { get; set; } = string.Empty; public string Departure { get; set; } = string.Empty;
        public string VisitId { get; set; } = string.Empty; public string Status { get; set; } = string.Empty;
        public bool Complementary { get; set; }
    }
    private sealed class PaymentLogInternal
    {
        public int Id { get; set; } public decimal Amount { get; set; } public string Method { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty; public DateTime? Date { get; set; }
        public string PaymentId { get; set; } = string.Empty; public string ChargeId { get; set; } = string.Empty;
        public string RefundId { get; set; } = string.Empty; public string ExternalRefundId { get; set; } = string.Empty;
        public string ReceiptUrl { get; set; } = string.Empty; public string PayMessage { get; set; } = string.Empty;
    }
    private sealed class TaxSettings
    {
        public decimal GstPercent { get; set; } public decimal BedTaxPercent { get; set; } public decimal BankTransferTaxPercent { get; set; }
        public bool IncludeInRate { get; set; } public string Label { get; set; } = "GST";
    }
    private sealed class StripeSettings { public string Secret { get; set; } = string.Empty; public string AccountId { get; set; } = string.Empty; }
    private sealed class CloverSettings { public string AccessToken { get; set; } = string.Empty; public string MerchantId { get; set; } = string.Empty; public string DeviceId { get; set; } = string.Empty; }
    private sealed class FbrSetting { public bool Enabled { get; set; } public int PosId { get; set; } public string ApiUrl { get; set; } = string.Empty; public string ItemCode { get; set; } = string.Empty; public string PctCode { get; set; } = string.Empty; public decimal TaxRate { get; set; } }
    private sealed class FbrLine { public int Id { get; set; } public string RoomNo { get; set; } = string.Empty; public string Description { get; set; } = string.Empty; public string DeductionInfo { get; set; } = string.Empty; public decimal Nights { get; set; } public decimal Rate { get; set; } public decimal Gst { get; set; } public decimal Bed { get; set; } public decimal Discount { get; set; } public decimal Total { get; set; } }

    private async Task<string> GetReservationTypeForGuestUpdateAsync(
        SqlConnection cn, string hotelId, string regId, CancellationToken ct)
    {
        await using var cmd = new SqlCommand(@"
SELECT TOP 1 ISNULL(LTRIM(RTRIM(reservtype)),'')
FROM
(
    -- Exact WebForms precedence: NewReservationsTB first, GuestInformationLogTB fallback.
    SELECT reservtype,0 AS ord,ID AS rid
    FROM dbo.NewReservationsTB
    WHERE hotel_id=@hotel AND reg_id=@reg
    UNION ALL
    SELECT reservtype,1 AS ord,ID AS rid
    FROM dbo.GuestInformationLogTB
    WHERE hotel_id=@hotel AND reg_id=@reg
) x
WHERE ISNULL(LTRIM(RTRIM(reservtype)),'')<>''
ORDER BY ord,rid DESC;", cn);
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
        return Convert.ToString(await cmd.ExecuteScalarAsync(ct))?.Trim() ?? string.Empty;
    }

    private async Task<DateChangeOutcome> ApplySingleReservationDateAndRateChangeAsync(
        SqlConnection cn, SqlTransaction tx, string hotelId, string regId,
        DateTime oldArrival, DateTime oldDeparture,
        DateTime newArrival, DateTime newDeparture,
        DateChangeTaxChoice dateTaxChoice,
        CancellationToken ct)
    {
        oldArrival = oldArrival.Date;
        oldDeparture = oldDeparture.Date;
        newArrival = newArrival.Date;
        newDeparture = newDeparture.Date;

        if (newDeparture <= newArrival)
            throw new InvalidOperationException("Departure date must be greater than arrival date.");

        if (newArrival == oldArrival && newDeparture > oldDeparture)
            return await ApplySingleReservationExtendLikeWebFormsAsync(
                cn, tx, hotelId, regId, oldArrival, oldDeparture, newDeparture, dateTaxChoice, ct);

        if (newArrival == oldArrival && newDeparture < oldDeparture)
            return await ApplySingleReservationShrinkLikeWebFormsAsync(
                cn, tx, hotelId, regId, oldArrival, oldDeparture, newDeparture, ct);

        if (newArrival == oldArrival && newDeparture == oldDeparture)
            return new DateChangeOutcome();

        return await ApplySingleReservationGeneralDateMoveAsync(
            cn, tx, hotelId, regId,
            oldArrival, oldDeparture, newArrival, newDeparture, ct);
    }

    private async Task<List<CheckInChargeRow>> GetActiveRoomRowsForDateChangeAsync(
        SqlConnection cn, SqlTransaction tx, string hotelId, string regId, CancellationToken ct)
    {
        var rows = await GetRoomRowsAsync(cn, tx, hotelId, regId, ct);
        return rows
            .Where(x => IsReservation(x.ReservationStatus) || IsCheckIn(x.ReservationStatus) ||
                        NormalizeStatus(x.ReservationStatus) == "provisional")
            .OrderBy(x => x.ArrivalDate ?? DateTime.MinValue)
            .ThenBy(x => x.Id)
            .ToList();
    }

    private async Task<bool> HasSingleDateChangeShapeAsync(
        SqlConnection cn, string hotelId, string regId, CancellationToken ct)
    {
        await using var cmd = new SqlCommand(@"
SELECT
    COUNT(DISTINCT NULLIF(LTRIM(RTRIM(ISNULL(room_no,''))),'')) AS RoomCount,
    COUNT(DISTINCT NULLIF(LTRIM(RTRIM(ISNULL([Type],''))),'')) AS TypeCount,
    COUNT(1) AS ActiveRowCount
FROM dbo.payments
WHERE hotel_id=@hotel
  AND reg_id=@reg
  AND LTRIM(RTRIM(ISNULL(descr,'')))='Room Rent'
  AND LOWER(LTRIM(RTRIM(ISNULL(res_status,'')))) IN
      ('reservation','reserved','check in','checkin','checked in','provisional');", cn);
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        if (!await rd.ReadAsync(ct)) return false;
        var roomCount = rd.IsDBNull(0) ? 0 : Convert.ToInt32(rd.GetValue(0), CultureInfo.InvariantCulture);
        var typeCount = rd.IsDBNull(1) ? 0 : Convert.ToInt32(rd.GetValue(1), CultureInfo.InvariantCulture);
        var rowCount = rd.IsDBNull(2) ? 0 : Convert.ToInt32(rd.GetValue(2), CultureInfo.InvariantCulture);
        // Multiple payment segments for the SAME room/category are valid (e.g. extensions).
        return rowCount > 0 && roomCount <= 1 && typeCount <= 1;
    }

    private static bool HasSingleDateChangeShape(IReadOnlyCollection<CheckInChargeRow> rows)
    {
        var active = rows.Where(x =>
                x.Description.Equals("Room Rent", StringComparison.OrdinalIgnoreCase) &&
                !IsCheckedOut(x.ReservationStatus))
            .ToList();
        if (active.Count == 0) return false;
        var rooms = active.Select(x => (x.RoomNo ?? string.Empty).Trim())
            .Where(x => x.Length > 0 && !x.Equals("UNASSIGNED", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).Count();
        var types = active.Select(x => (x.Category ?? string.Empty).Trim())
            .Where(x => x.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).Count();
        return rooms <= 1 && types <= 1;
    }

    private static void EnsureSingleRoomDateChangeShape(IReadOnlyCollection<CheckInChargeRow> rows)
    {
        if (rows.Count == 0)
            throw new InvalidOperationException("No Room Rent row was found for this reservation.");

        var rooms = rows
            .Select(x => (x.RoomNo ?? string.Empty).Trim())
            .Where(x => x.Length > 0 && !x.Equals("UNASSIGNED", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var types = rows
            .Select(x => (x.Category ?? string.Empty).Trim())
            .Where(x => x.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (rooms.Count > 1 || types.Count > 1)
            throw new InvalidOperationException(
                "This reservation contains more than one room/category. Please change its dates from the Front Desk calendar instead.");
    }

    private static int GetDateChangeRowNights(CheckInChargeRow row, DateTime fallbackArrival, DateTime fallbackDeparture)
    {
        var arr = row.ArrivalDate?.Date ?? fallbackArrival.Date;
        var dep = row.DepartureDate?.Date ?? fallbackDeparture.Date;
        var dateNights = (dep - arr).Days;
        if (dateNights > 0) return dateNights;
        var stored = (int)Math.Round(row.Nights, 0, MidpointRounding.AwayFromZero);
        return stored > 0 ? stored : 1;
    }

    private static decimal GetDateChangeBaseAmountLikeWebForms(CheckInChargeRow row)
    {
        // Native WebForms stores the whole-stay room base in Rate. Earlier MVC
        // builds stored nightly Rate + whole-stay Charge. Detect that layout so
        // Extend/Shrink gives the same nightly result for both existing data shapes.
        if (row.Rate > 0m && row.Charge > 0m && row.Nights > 1m)
        {
            var expectedCharge = Math.Round(row.Rate * row.Nights, 2, MidpointRounding.AwayFromZero);
            if (Math.Abs(expectedCharge - row.Charge) <= 0.05m)
                return row.Charge;
        }
        if (row.Rate > 0m) return row.Rate;
        if (row.Charge > 0m) return row.Charge;
        if (row.TotalAmount > 0m)
        {
            var baseAmount = row.TotalAmount - row.Gst - row.BedTax;
            return baseAmount >= 0m ? baseAmount : row.TotalAmount;
        }
        return 0m;
    }

    private async Task<bool> IsRoomAvailableForGuestDateChangeAsync(
        SqlConnection cn, SqlTransaction tx, string hotelId, string regId,
        string roomNo, string roomCategory, DateTime arrival, DateTime departure,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(roomNo) ||
            roomNo.Equals("UNASSIGNED", StringComparison.OrdinalIgnoreCase))
            return true;

        try
        {
            await using var cmd = new SqlCommand(@"
IF EXISTS
(
    SELECT 1
    FROM dbo.RoomBlocksTB rb
    WHERE rb.HotelID=@hotel
      AND LTRIM(RTRIM(ISNULL(rb.RoomNo,'')))=LTRIM(RTRIM(@room))
      AND rb.IsActive=1
      AND CAST(rb.BlockStartDate AS date)<@dep
      AND @arr<DATEADD(day,1,CAST(ISNULL(rb.BlockEndDate,'9999-12-31') AS date))
)
BEGIN SELECT 0; RETURN; END;

IF EXISTS
(
    SELECT 1
    FROM dbo.payments p
    WHERE p.hotel_id=@hotel
      AND LTRIM(RTRIM(ISNULL(p.room_no,'')))=LTRIM(RTRIM(@room))
      AND LTRIM(RTRIM(ISNULL(p.descr,'')))='Room Rent'
      AND ISNULL(p.reg_id,'')<>@reg
      AND LOWER(LTRIM(RTRIM(ISNULL(p.res_status,'')))) IN ('reservation','check in','checked in','checkin','provisional')
      AND COALESCE(TRY_CONVERT(date,p.ArrivalDate,110),TRY_CONVERT(date,p.ArrivalDate,23),TRY_CONVERT(date,p.ArrivalDate,101),TRY_CONVERT(date,p.ArrivalDate,103),TRY_CONVERT(date,p.ArrivalDate))<@dep
      AND @arr<COALESCE(TRY_CONVERT(date,p.DepartureDate,110),TRY_CONVERT(date,p.DepartureDate,23),TRY_CONVERT(date,p.DepartureDate,101),TRY_CONVERT(date,p.DepartureDate,103),TRY_CONVERT(date,p.DepartureDate))
)
BEGIN SELECT 0; RETURN; END;

IF EXISTS
(
    SELECT 1 FROM dbo.RoomsTB r
    WHERE r.Hotel_id=@hotel
      AND LTRIM(RTRIM(ISNULL(r.room_no,'')))=LTRIM(RTRIM(@room))
      AND (@category='' OR LTRIM(RTRIM(ISNULL(r.room_category,'')))=LTRIM(RTRIM(@category)))
)
BEGIN SELECT 1; RETURN; END;
SELECT 0;", cn, tx);
            cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
            cmd.Parameters.Add("@room", SqlDbType.VarChar, 50).Value = roomNo.Trim();
            cmd.Parameters.Add("@category", SqlDbType.VarChar, 150).Value = roomCategory ?? string.Empty;
            cmd.Parameters.Add("@arr", SqlDbType.Date).Value = arrival.Date;
            cmd.Parameters.Add("@dep", SqlDbType.Date).Value = departure.Date;
            return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) == 1;
        }
        catch (SqlException ex)
        {
            _logger.LogDebug(ex, "RoomBlocks-compatible availability check fell back to payment overlap check.");
            return await IsRoomAvailableAsync(cn, tx, hotelId, roomCategory, roomNo, arrival, departure, regId, ct);
        }
    }

    private async Task<string> GetDateChangePlanIdAsync(
        SqlConnection cn, SqlTransaction tx, string hotelId, string regId,
        CheckInChargeRow row, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(row.RatePlanId)) return row.RatePlanId.Trim();
        await using var cmd = new SqlCommand(@"
SELECT TOP 1 PlanId
FROM
(
    SELECT NULLIF(LTRIM(RTRIM(rateplan_id)),'') PlanId,0 ord,ID rid
    FROM dbo.GuestInformationLogTB WHERE hotel_id=@hotel AND reg_id=@reg
    UNION ALL
    SELECT NULLIF(LTRIM(RTRIM(rateplan)),''),1,ID
    FROM dbo.payments
    WHERE hotel_id=@hotel AND reg_id=@reg AND descr='Room Rent' AND (@type='' OR [Type]=@type)
    UNION ALL
    SELECT NULLIF(LTRIM(RTRIM(plan_name)),''),2,0
    FROM dbo.NewReservationRate WHERE hotel_id=@hotel AND reg_id=@reg
) x
WHERE PlanId IS NOT NULL
ORDER BY ord,rid DESC;", cn, tx);
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
        cmd.Parameters.Add("@type", SqlDbType.VarChar, 150).Value = row.Category ?? string.Empty;
        return Convert.ToString(await cmd.ExecuteScalarAsync(ct))?.Trim() ?? string.Empty;
    }

    // A new date segment must inherit the correct physical room's occupancy,
    // not a zero-filled parent payment row. Do not combine guest counts from
    // different rooms or from unrelated reservations/hotels.
    private static async Task<(int Adults,int Children,int Infants)> GetRoomExtensionCountsAsync(
        SqlConnection cn, SqlTransaction tx, string hotelId, string regId,
        string roomNo, int parentId, CancellationToken ct)
    {
        await using var cmd = new SqlCommand(@"
SELECT TOP (1)
 ISNULL(TRY_CONVERT(int,room_adults),0) AS adults,
 ISNULL(TRY_CONVERT(int,room_children),0) AS children,
 ISNULL(TRY_CONVERT(int,room_infants),0) AS infants
FROM dbo.payments
WHERE hotel_id=@hotel AND reg_id=@reg AND LTRIM(RTRIM(ISNULL(room_no,'')))=@room
 AND LTRIM(RTRIM(ISNULL(descr,'')))='Room Rent'
 AND ISNULL(TRY_CONVERT(int,room_adults),0)+ISNULL(TRY_CONVERT(int,room_children),0)+ISNULL(TRY_CONVERT(int,room_infants),0)>0
ORDER BY ID DESC;", cn, tx);
        cmd.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotelId;
        cmd.Parameters.Add("@reg",SqlDbType.VarChar,100).Value=regId;
        cmd.Parameters.Add("@room",SqlDbType.VarChar,50).Value=roomNo ?? string.Empty;
        cmd.Parameters.Add("@parent",SqlDbType.Int).Value=parentId;
        await using var rd=await cmd.ExecuteReaderAsync(ct);
        if(await rd.ReadAsync(ct))
            return (Math.Max(0,I(rd,"adults")),Math.Max(0,I(rd,"children")),Math.Max(0,I(rd,"infants")));
        // A zero-count legacy parent may predate per-room occupancy columns.
        // Use the master guest totals ONLY when precisely one physical room has
        // Room Rent rows. For multi-room reservations require staff to edit counts.
        await rd.DisposeAsync();
        await using var fallback = new SqlCommand(@"
IF (SELECT COUNT(DISTINCT LTRIM(RTRIM(ISNULL(room_no,''))))
    FROM dbo.payments WHERE hotel_id=@hotel AND reg_id=@reg
      AND LTRIM(RTRIM(ISNULL(descr,'')))='Room Rent'
      AND NULLIF(LTRIM(RTRIM(ISNULL(room_no,''))),'') IS NOT NULL
      AND UPPER(LTRIM(RTRIM(ISNULL(room_no,''))))<>'UNASSIGNED')=1
BEGIN
 SELECT TOP (1) adults, minors FROM
 (
  SELECT 1 AS prio,ID AS record_id,
   ISNULL(TRY_CONVERT(int,NumberOfAdults),0) AS adults,
   ISNULL(TRY_CONVERT(int,NumberOfMinors),0) AS minors
  FROM dbo.GuestInformationLogTB WHERE hotel_id=@hotel AND reg_id=@reg
  UNION ALL
  SELECT 2,ID,ISNULL(TRY_CONVERT(int,number_of_adult),0),
   ISNULL(TRY_CONVERT(int,number_of_minor),0)
  FROM dbo.NewReservationsTB WHERE hotel_id=@hotel AND reg_id=@reg
 ) AS master ORDER BY prio,record_id DESC;
END", cn, tx);
        fallback.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        fallback.Parameters.Add("@reg", SqlDbType.VarChar, 100).Value = regId;
        await using var counts = await fallback.ExecuteReaderAsync(ct);
        if (await counts.ReadAsync(ct))
            return (Math.Max(0,I(counts,"adults")),Math.Max(0,I(counts,"minors")),0);
        return (0,0,0); // No reliable room-specific occupancy available.
    }

    private async Task<DateChangeOutcome> ApplySingleReservationExtendLikeWebFormsAsync(
        SqlConnection cn, SqlTransaction tx, string hotelId, string regId,
        DateTime arrival, DateTime oldDeparture, DateTime newDeparture,
        DateChangeTaxChoice dateTaxChoice,
        CancellationToken ct)
    {
        if (newDeparture.Date <= oldDeparture.Date)
            throw new InvalidOperationException("New departure must be after old departure.");

        var rows = await GetActiveRoomRowsForDateChangeAsync(cn, tx, hotelId, regId, ct);
        if (rows.Count == 0)
            throw new InvalidOperationException("No Room Rent row was found for this reservation.");

        if (!HasSingleDateChangeShape(rows))
            return await ApplyMultiRoomExtendLikeWebFormsAsync(
                cn, tx, hotelId, regId, arrival, oldDeparture, newDeparture, rows, dateTaxChoice, ct);

        var roomNo = rows.Select(x => x.RoomNo?.Trim() ?? string.Empty)
            .FirstOrDefault(x => x.Length > 0 && !x.Equals("UNASSIGNED", StringComparison.OrdinalIgnoreCase)) ?? string.Empty;
        var roomType = rows.Select(x => x.Category?.Trim() ?? string.Empty).FirstOrDefault(x => x.Length > 0) ?? string.Empty;
        if (roomNo.Length > 0 &&
            !await IsRoomAvailableForGuestDateChangeAsync(cn, tx, hotelId, regId, roomNo, roomType, arrival, newDeparture, ct))
            throw new InvalidOperationException("The assigned room is blocked or already occupied during the extended dates.");

        var parent = rows
            .Where(x => x.DepartureDate.HasValue && x.DepartureDate.Value.Date == oldDeparture.Date)
            .OrderByDescending(x => x.Id)
            .FirstOrDefault()
            ?? rows.OrderByDescending(x => x.DepartureDate ?? DateTime.MinValue).ThenByDescending(x => x.Id).First();

        var parentArrival = parent.ArrivalDate?.Date ?? arrival.Date;
        var parentOldDeparture = parent.DepartureDate?.Date ?? oldDeparture.Date;
        if (parentOldDeparture != oldDeparture.Date) parentOldDeparture = oldDeparture.Date;
        var oldRowNights = GetDateChangeRowNights(parent, parentArrival, parentOldDeparture);
        var extDays = (newDeparture.Date - oldDeparture.Date).Days;
        if (extDays <= 0) throw new InvalidOperationException("Invalid extension days.");

        var oldBaseTotal = GetDateChangeBaseAmountLikeWebForms(parent);
        var perNightRate = oldRowNights > 0
            ? Math.Round(oldBaseTotal / oldRowNights, 2, MidpointRounding.AwayFromZero)
            : 0m;
        var extensionBase = Math.Round(perNightRate * extDays, 2, MidpointRounding.AwayFromZero);

        // When the UI explicitly confirms the tax choice, use that choice.
        // For an older/stale client that does not send the choice, preserve the
        // existing stay's tax pattern so an already-taxed reservation is not
        // accidentally extended with zero VAT/GST/Bed Tax.
        var applyGst = dateTaxChoice.SelectionConfirmed
            ? dateTaxChoice.ApplyGst
            : rows.Any(x => x.Gst > 0m) && dateTaxChoice.GstPercent > 0m;
        var applyBedTax = dateTaxChoice.SelectionConfirmed
            ? dateTaxChoice.ApplyBedTax
            : rows.Any(x => x.BedTax > 0m) && dateTaxChoice.BedTaxPercent > 0m;

        var extensionGst = applyGst
            ? Math.Round(extensionBase * dateTaxChoice.GstPercent / 100m, 2, MidpointRounding.AwayFromZero)
            : 0m;
        var extensionBed = applyBedTax
            ? Math.Round(extensionBase * dateTaxChoice.BedTaxPercent / 100m, 2, MidpointRounding.AwayFromZero)
            : 0m;
        var extensionTotal = Math.Round(extensionBase + extensionGst + extensionBed, 2, MidpointRounding.AwayFromZero);

        await using (var dup = new SqlCommand(@"
SELECT COUNT(1)
FROM dbo.payments
WHERE hotel_id=@hotel AND reg_id=@reg AND descr='Room Rent'
  AND LTRIM(RTRIM(ISNULL(room_no,'')))=LTRIM(RTRIM(@room))
  AND LTRIM(RTRIM(ISNULL([Type],'')))=LTRIM(RTRIM(@type))
  AND LTRIM(RTRIM(ISNULL(rateplan,'')))=LTRIM(RTRIM(@plan))
  AND COALESCE(TRY_CONVERT(date,ArrivalDate,110),TRY_CONVERT(date,ArrivalDate,23),TRY_CONVERT(date,ArrivalDate,101),TRY_CONVERT(date,ArrivalDate,103),TRY_CONVERT(date,ArrivalDate))=@arr
  AND COALESCE(TRY_CONVERT(date,DepartureDate,110),TRY_CONVERT(date,DepartureDate,23),TRY_CONVERT(date,DepartureDate,101),TRY_CONVERT(date,DepartureDate,103),TRY_CONVERT(date,DepartureDate))=@dep;", cn, tx))
        {
            dup.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            dup.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
            dup.Parameters.Add("@room", SqlDbType.VarChar, 50).Value = parent.RoomNo ?? string.Empty;
            dup.Parameters.Add("@type", SqlDbType.VarChar, 150).Value = parent.Category ?? string.Empty;
            dup.Parameters.Add("@plan", SqlDbType.VarChar, 100).Value = parent.RatePlanId ?? string.Empty;
            dup.Parameters.Add("@arr", SqlDbType.Date).Value = oldDeparture.Date;
            dup.Parameters.Add("@dep", SqlDbType.Date).Value = newDeparture.Date;
            if (Convert.ToInt32(await dup.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) > 0)
                throw new InvalidOperationException("Extension row already exists for the selected dates. Please refresh the reservation.");
        }

        var occupancy=await GetRoomExtensionCountsAsync(cn,tx,hotelId,regId,roomNo,parent.Id,ct);
        await using (var ins = new SqlCommand(@"
INSERT INTO dbo.payments
([Type],room_no,ArrivalDate,DepartureDate,NumberOfRoom,rate,charge,Nights,totalamount,reg_id,hotel_id,payment_status,currentdate,descr,res_status,rateplan,rateplanname,GST,Bed,category_id,room_adults,room_children,room_infants)
SELECT [Type],room_no,@arrDate,@depDate,ISNULL(NumberOfRoom,1),@rate,@charge,@nights,@total,reg_id,hotel_id,payment_status,GETDATE(),descr,res_status,rateplan,rateplanname,@gst,@bed,category_id,@roomAdults,@roomChildren,@roomInfants
FROM dbo.payments
WHERE ID=@parentId AND hotel_id=@hotel AND reg_id=@reg;", cn, tx))
        {
            ins.Parameters.Add("@arrDate", SqlDbType.VarChar, 50).Value = FmtLegacyDate(oldDeparture);
            ins.Parameters.Add("@depDate", SqlDbType.VarChar, 50).Value = FmtLegacyDate(newDeparture);
            ins.Parameters.Add("@rate", SqlDbType.Decimal).Value = extensionBase;
            ins.Parameters.Add("@charge", SqlDbType.Decimal).Value = extensionBase;
            ins.Parameters.Add("@nights", SqlDbType.Int).Value = extDays;
            ins.Parameters.Add("@total", SqlDbType.Decimal).Value = extensionTotal;
            ins.Parameters.Add("@gst", SqlDbType.Decimal).Value = extensionGst;
            ins.Parameters.Add("@bed", SqlDbType.Decimal).Value = extensionBed;
            ins.Parameters.Add("@roomAdults", SqlDbType.Int).Value = occupancy.Adults;
            ins.Parameters.Add("@roomChildren", SqlDbType.Int).Value = occupancy.Children;
            ins.Parameters.Add("@roomInfants", SqlDbType.Int).Value = occupancy.Infants;
            ins.Parameters.Add("@parentId", SqlDbType.Int).Value = parent.Id;
            ins.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            ins.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
            if (await ins.ExecuteNonQueryAsync(ct) <= 0)
                throw new InvalidOperationException("Failed to insert extension payment row.");
        }

        var localCategoryId = await GetRoomLocalCategoryIdAsync(cn, tx, hotelId, parent.RoomNo, parent.Category, ct);
        var planId = await GetDateChangePlanIdAsync(cn, tx, hotelId, regId, parent, ct);
        if (planId.Length > 0 && localCategoryId.Length > 0 && perNightRate > 0m)
        {
            var quote = new RateQuoteResult { Total = extensionBase, StayCount = extDays, StayUnit = "Nights" };
            for (var d = oldDeparture.Date; d < newDeparture.Date; d = d.AddDays(1))
                quote.Rates.Add(new DailyRateRow { Date = d, Rate = perNightRate, Source = "WebForms Extend" });
            await StoreRateSnapshotAsync(cn, tx, hotelId, regId, localCategoryId, planId, quote, ct);
        }

        await SyncDateChangeMasterDatesAsync(cn, tx, hotelId, regId, ct);
        return new DateChangeOutcome { CategoryId = localCategoryId };
    }


    private async Task<DateChangeOutcome> ApplyMultiRoomExtendLikeWebFormsAsync(
        SqlConnection cn, SqlTransaction tx, string hotelId, string regId,
        DateTime arrival, DateTime oldDeparture, DateTime newDeparture,
        IReadOnlyCollection<CheckInChargeRow> rows,
        DateChangeTaxChoice dateTaxChoice,
        CancellationToken ct)
    {
        var extDays = (newDeparture.Date - oldDeparture.Date).Days;
        if (extDays <= 0)
            throw new InvalidOperationException("Invalid extension days.");

        var parents = rows
            .Where(x => !string.IsNullOrWhiteSpace(x.RoomNo) &&
                        !x.RoomNo.Equals("UNASSIGNED", StringComparison.OrdinalIgnoreCase))
            .GroupBy(x => x.RoomNo.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(g =>
                g.Where(x => x.DepartureDate.HasValue &&
                             x.DepartureDate.Value.Date == oldDeparture.Date)
                 .OrderByDescending(x => x.Id)
                 .FirstOrDefault()
                ?? g.OrderByDescending(x => x.DepartureDate ?? DateTime.MinValue)
                    .ThenByDescending(x => x.Id)
                    .First())
            .Where(x => x.DepartureDate.HasValue &&
                        x.DepartureDate.Value.Date == oldDeparture.Date)
            .ToList();

        if (parents.Count == 0)
            throw new InvalidOperationException(
                "No active room ending on the current departure date could be extended.");

        var categoryIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var parent in parents)
        {
            var roomNo = (parent.RoomNo ?? string.Empty).Trim();
            var roomType = (parent.Category ?? string.Empty).Trim();

            if (roomNo.Length > 0 &&
                !await IsRoomAvailableForGuestDateChangeAsync(
                    cn, tx, hotelId, regId, roomNo, roomType, arrival, newDeparture, ct))
            {
                throw new InvalidOperationException(
                    $"Room {roomNo} is blocked or already occupied during the extended dates.");
            }

            var parentArrival = parent.ArrivalDate?.Date ?? arrival.Date;
            var parentOldDeparture = parent.DepartureDate?.Date ?? oldDeparture.Date;
            var oldRowNights = GetDateChangeRowNights(parent, parentArrival, parentOldDeparture);

            var oldBaseTotal = GetDateChangeBaseAmountLikeWebForms(parent);
            var perNightRate = oldRowNights > 0
                ? Math.Round(oldBaseTotal / oldRowNights, 2, MidpointRounding.AwayFromZero)
                : 0m;
            var extensionBase = Math.Round(
                perNightRate * extDays, 2, MidpointRounding.AwayFromZero);

            var applyGst = dateTaxChoice.SelectionConfirmed
                ? dateTaxChoice.ApplyGst
                : rows.Any(x => x.Gst > 0m) && dateTaxChoice.GstPercent > 0m;
            var applyBedTax = dateTaxChoice.SelectionConfirmed
                ? dateTaxChoice.ApplyBedTax
                : rows.Any(x => x.BedTax > 0m) && dateTaxChoice.BedTaxPercent > 0m;
            var extensionGst = applyGst
                ? Math.Round(extensionBase * dateTaxChoice.GstPercent / 100m, 2, MidpointRounding.AwayFromZero)
                : 0m;
            var extensionBed = applyBedTax
                ? Math.Round(extensionBase * dateTaxChoice.BedTaxPercent / 100m, 2, MidpointRounding.AwayFromZero)
                : 0m;
            var extensionTotal = Math.Round(extensionBase + extensionGst + extensionBed, 2, MidpointRounding.AwayFromZero);

            await using (var dup = new SqlCommand(@"
SELECT COUNT(1)
FROM dbo.payments
WHERE hotel_id=@hotel AND reg_id=@reg AND descr='Room Rent'
  AND LTRIM(RTRIM(ISNULL(room_no,'')))=LTRIM(RTRIM(@room))
  AND COALESCE(TRY_CONVERT(date,ArrivalDate,110),TRY_CONVERT(date,ArrivalDate,23),TRY_CONVERT(date,ArrivalDate,101),TRY_CONVERT(date,ArrivalDate,103),TRY_CONVERT(date,ArrivalDate))=@arr
  AND COALESCE(TRY_CONVERT(date,DepartureDate,110),TRY_CONVERT(date,DepartureDate,23),TRY_CONVERT(date,DepartureDate,101),TRY_CONVERT(date,DepartureDate,103),TRY_CONVERT(date,DepartureDate))=@dep;", cn, tx))
            {
                dup.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                dup.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
                dup.Parameters.Add("@room", SqlDbType.VarChar, 50).Value = roomNo;
                dup.Parameters.Add("@arr", SqlDbType.Date).Value = oldDeparture.Date;
                dup.Parameters.Add("@dep", SqlDbType.Date).Value = newDeparture.Date;
                if (Convert.ToInt32(await dup.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) > 0)
                    continue;
            }

            var roomCounts = await GetRoomExtensionCountsAsync(cn,tx,hotelId,regId,roomNo,parent.Id,ct);
            await using (var ins = new SqlCommand(@"
INSERT INTO dbo.payments
([Type],room_no,ArrivalDate,DepartureDate,NumberOfRoom,rate,charge,Nights,totalamount,
 reg_id,hotel_id,payment_status,currentdate,descr,res_status,rateplan,rateplanname,
 GST,Bed,discount,GuestName,category_id,room_adults,room_children,room_infants)
SELECT [Type],room_no,@arrDate,@depDate,ISNULL(NumberOfRoom,1),@rate,@charge,@nights,@total,
       reg_id,hotel_id,payment_status,GETDATE(),descr,res_status,rateplan,rateplanname,
       @gst,@bed,0,GuestName,category_id,@roomAdults,@roomChildren,@roomInfants
FROM dbo.payments
WHERE ID=@parentId AND hotel_id=@hotel AND reg_id=@reg;", cn, tx))
            {
                ins.Parameters.Add("@arrDate", SqlDbType.VarChar, 50).Value = FmtLegacyDate(oldDeparture);
                ins.Parameters.Add("@depDate", SqlDbType.VarChar, 50).Value = FmtLegacyDate(newDeparture);
                ins.Parameters.Add("@rate", SqlDbType.Decimal).Value = extensionBase;
                ins.Parameters.Add("@charge", SqlDbType.Decimal).Value = extensionBase;
                ins.Parameters.Add("@nights", SqlDbType.Int).Value = extDays;
                ins.Parameters.Add("@total", SqlDbType.Decimal).Value = extensionTotal;
                ins.Parameters.Add("@gst", SqlDbType.Decimal).Value = extensionGst;
                ins.Parameters.Add("@bed", SqlDbType.Decimal).Value = extensionBed;
                ins.Parameters.Add("@roomAdults", SqlDbType.Int).Value = roomCounts.Adults;
                ins.Parameters.Add("@roomChildren", SqlDbType.Int).Value = roomCounts.Children;
                ins.Parameters.Add("@roomInfants", SqlDbType.Int).Value = roomCounts.Infants;
                ins.Parameters.Add("@parentId", SqlDbType.Int).Value = parent.Id;
                ins.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                ins.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;

                if (await ins.ExecuteNonQueryAsync(ct) <= 0)
                    throw new InvalidOperationException(
                        $"Failed to insert the extension row for room {roomNo}.");
            }

            var localCategoryId = await GetRoomLocalCategoryIdAsync(
                cn, tx, hotelId, parent.RoomNo, parent.Category, ct);
            if (localCategoryId.Length > 0)
                categoryIds.Add(localCategoryId);

            var planId = await GetDateChangePlanIdAsync(
                cn, tx, hotelId, regId, parent, ct);
            if (planId.Length > 0 && localCategoryId.Length > 0 && perNightRate > 0m)
            {
                var quote = new RateQuoteResult
                {
                    Total = extensionBase,
                    StayCount = extDays,
                    StayUnit = "Nights"
                };
                for (var d = oldDeparture.Date; d < newDeparture.Date; d = d.AddDays(1))
                    quote.Rates.Add(new DailyRateRow
                    {
                        Date = d,
                        Rate = perNightRate,
                        Source = "MVC Multi-room Extend"
                    });
                await StoreRateSnapshotAsync(
                    cn, tx, hotelId, regId, localCategoryId, planId, quote, ct);
            }
        }

        await SyncDateChangeMasterDatesAsync(cn, tx, hotelId, regId, ct);

        return new DateChangeOutcome
        {
            CategoryId = categoryIds.Count == 1 ? categoryIds.First() : string.Empty
        };
    }

    private async Task<DateChangeOutcome> ApplySingleReservationShrinkLikeWebFormsAsync(
        SqlConnection cn, SqlTransaction tx, string hotelId, string regId,
        DateTime arrival, DateTime oldDeparture, DateTime newDeparture,
        CancellationToken ct)
    {
        if (newDeparture.Date <= arrival.Date)
            throw new InvalidOperationException("Departure date must be greater than arrival date.");
        if (newDeparture.Date >= oldDeparture.Date)
            throw new InvalidOperationException("New departure must be before old departure.");

        var rows = await GetActiveRoomRowsForDateChangeAsync(cn, tx, hotelId, regId, ct);
        if (rows.Count == 0)
            throw new InvalidOperationException("No Room Rent row was found for this reservation.");

        foreach (var room in rows
            .Where(x => !string.IsNullOrWhiteSpace(x.RoomNo) &&
                        !x.RoomNo.Equals("UNASSIGNED", StringComparison.OrdinalIgnoreCase))
            .GroupBy(x => new { Room = x.RoomNo.Trim(), Type = (x.Category ?? string.Empty).Trim() })
            .Select(g => g.Key))
        {
            if (!await IsRoomAvailableForGuestDateChangeAsync(
                    cn, tx, hotelId, regId, room.Room, room.Type, arrival, newDeparture, ct))
                throw new InvalidOperationException(
                    $"Room {room.Room} is not available for the selected stay range.");
        }

        var categoryIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var changed = false;
        foreach (var row in rows.OrderByDescending(x => x.ArrivalDate ?? DateTime.MinValue).ThenByDescending(x => x.Id))
        {
            var rowArrival = row.ArrivalDate?.Date ?? arrival.Date;
            var rowDeparture = row.DepartureDate?.Date ?? oldDeparture.Date;
            var catId = await GetRoomLocalCategoryIdAsync(cn, tx, hotelId, row.RoomNo, row.Category, ct);
            if (catId.Length > 0) categoryIds.Add(catId);

            if (rowArrival >= newDeparture.Date)
            {
                await using var del = new SqlCommand(@"
DELETE FROM dbo.payments WHERE ID=@id AND hotel_id=@hotel AND reg_id=@reg AND descr='Room Rent';", cn, tx);
                del.Parameters.Add("@id", SqlDbType.Int).Value = row.Id;
                del.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                del.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
                await del.ExecuteNonQueryAsync(ct);
                changed = true;
                continue;
            }

            if (rowDeparture <= newDeparture.Date) continue;

            var oldRowNights = GetDateChangeRowNights(row, rowArrival, rowDeparture);
            var newRowNights = (newDeparture.Date - rowArrival).Days;
            if (newRowNights < 1)
            {
                await using var del = new SqlCommand(@"
DELETE FROM dbo.payments WHERE ID=@id AND hotel_id=@hotel AND reg_id=@reg AND descr='Room Rent';", cn, tx);
                del.Parameters.Add("@id", SqlDbType.Int).Value = row.Id;
                del.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                del.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
                await del.ExecuteNonQueryAsync(ct);
                changed = true;
                continue;
            }

            var baseForRate = GetDateChangeBaseAmountLikeWebForms(row);
            var perRate = oldRowNights > 0 ? baseForRate / oldRowNights : 0m;
            var perGst = oldRowNights > 0 ? row.Gst / oldRowNights : 0m;
            var perBed = oldRowNights > 0 ? row.BedTax / oldRowNights : 0m;
            var newRate = Math.Round(perRate * newRowNights, 2, MidpointRounding.AwayFromZero);
            var newGst = Math.Round(perGst * newRowNights, 2, MidpointRounding.AwayFromZero);
            var newBed = Math.Round(perBed * newRowNights, 2, MidpointRounding.AwayFromZero);
            var newTotal = Math.Round(newRate + newGst + newBed, 2, MidpointRounding.AwayFromZero);

            await using var upd = new SqlCommand(@"
UPDATE dbo.payments
SET rate=@rate,charge=@rate,Nights=@nights,GST=@gst,Bed=@bed,totalamount=@total,DepartureDate=@departure
WHERE ID=@id AND hotel_id=@hotel AND reg_id=@reg;", cn, tx);
            upd.Parameters.Add("@rate", SqlDbType.Decimal).Value = newRate;
            upd.Parameters.Add("@nights", SqlDbType.Int).Value = newRowNights;
            upd.Parameters.Add("@gst", SqlDbType.Decimal).Value = newGst;
            upd.Parameters.Add("@bed", SqlDbType.Decimal).Value = newBed;
            upd.Parameters.Add("@total", SqlDbType.Decimal).Value = newTotal;
            upd.Parameters.Add("@departure", SqlDbType.VarChar, 50).Value = FmtLegacyDate(newDeparture);
            upd.Parameters.Add("@id", SqlDbType.Int).Value = row.Id;
            upd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            upd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
            await upd.ExecuteNonQueryAsync(ct);
            changed = true;
        }

        if (!changed)
            throw new InvalidOperationException("No Room Rent row could be shortened for the selected departure date.");

        try
        {
            await using var delRates = new SqlCommand(@"
DELETE FROM dbo.NewReservationRate
WHERE hotel_id=@hotel AND reg_id=@reg AND rate_date>=@departure;", cn, tx);
            delRates.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            delRates.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
            delRates.Parameters.Add("@departure", SqlDbType.Date).Value = newDeparture.Date;
            await delRates.ExecuteNonQueryAsync(ct);
        }
        catch (SqlException ex) { _logger.LogDebug(ex, "Unable to trim nightly rate snapshot during shrink."); }

        await SyncDateChangeMasterDatesAsync(cn, tx, hotelId, regId, ct);
        return new DateChangeOutcome { CategoryId = categoryIds.Count == 1 ? categoryIds.First() : string.Empty };
    }

    private async Task<DateChangeOutcome> ApplySingleReservationGeneralDateMoveAsync(
        SqlConnection cn, SqlTransaction tx, string hotelId, string regId,
        DateTime oldArrival, DateTime oldDeparture,
        DateTime newArrival, DateTime newDeparture,
        CancellationToken ct)
    {
        var rows = await GetActiveRoomRowsForDateChangeAsync(cn, tx, hotelId, regId, ct);
        EnsureSingleRoomDateChangeShape(rows);

        var roomNo = rows.Select(x => x.RoomNo?.Trim() ?? string.Empty)
            .FirstOrDefault(x => x.Length > 0 && !x.Equals("UNASSIGNED", StringComparison.OrdinalIgnoreCase)) ?? string.Empty;
        var roomType = rows.Select(x => x.Category?.Trim() ?? string.Empty).FirstOrDefault(x => x.Length > 0) ?? string.Empty;
        if (roomNo.Length > 0 &&
            !await IsRoomAvailableForGuestDateChangeAsync(cn, tx, hotelId, regId, roomNo, roomType, newArrival, newDeparture, ct))
            throw new InvalidOperationException("The assigned room is blocked or already occupied during the selected arrival/departure range.");

        var totalNewNights = (newDeparture.Date - newArrival.Date).Days;
        if (totalNewNights <= 0)
            throw new InvalidOperationException("The selected stay must contain at least one night.");

        var cursor = newArrival.Date;
        var remainingNights = totalNewNights;
        var categoryIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            var oldRowNights = GetDateChangeRowNights(row, oldArrival, oldDeparture);
            var rowNewNights = remainingNights <= 0
                ? 0
                : i == rows.Count - 1
                    ? remainingNights
                    : Math.Min(oldRowNights, remainingNights);

            if (rowNewNights <= 0)
            {
                await using var del = new SqlCommand("DELETE FROM dbo.payments WHERE ID=@id AND hotel_id=@hotel AND reg_id=@reg AND descr='Room Rent';", cn, tx);
                del.Parameters.Add("@id", SqlDbType.Int).Value = row.Id;
                del.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                del.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
                await del.ExecuteNonQueryAsync(ct);
                continue;
            }

            var rowArrival = cursor;
            var rowDeparture = cursor.AddDays(rowNewNights);
            cursor = rowDeparture;
            remainingNights -= rowNewNights;

            var categoryId = await GetRoomLocalCategoryIdAsync(cn, tx, hotelId, row.RoomNo, row.Category, ct);
            if (categoryId.Length > 0) categoryIds.Add(categoryId);
            var planId = await GetDateChangePlanIdAsync(cn, tx, hotelId, regId, row, ct);

            var oldBase = GetDateChangeBaseAmountLikeWebForms(row);
            var fallbackPerNight = oldRowNights > 0 ? oldBase / oldRowNights : 0m;
            decimal newBase;
            RateQuoteResult? quote = null;
            if (planId.Length > 0 && categoryId.Length > 0)
            {
                try
                {
                    quote = await GetRateQuoteInternalAsync(cn, tx, hotelId, new RateQuoteRequest
                    {
                        RegId = regId,
                        CategoryId = categoryId,
                        PlanId = planId,
                        ArrivalDate = rowArrival,
                        DepartureDate = rowDeparture
                    }, ct);
                }
                catch { quote = null; }
            }
            newBase = quote != null && quote.Total > 0m
                ? Math.Round(quote.Total, 2, MidpointRounding.AwayFromZero)
                : Math.Round(fallbackPerNight * rowNewNights, 2, MidpointRounding.AwayFromZero);

            if (quote != null && quote.Rates.Count > 0 && categoryId.Length > 0 && planId.Length > 0)
                await StoreRateSnapshotAsync(cn, tx, hotelId, regId, categoryId, planId, quote, ct);

            var gstRatio = oldBase > 0m ? row.Gst / oldBase : 0m;
            var bedRatio = oldBase > 0m ? row.BedTax / oldBase : 0m;
            var newTaxable = Math.Max(0m, newBase - row.Discount);
            var newGst = Math.Round(newTaxable * gstRatio, 2, MidpointRounding.AwayFromZero);
            var newBed = Math.Round(newTaxable * bedRatio, 2, MidpointRounding.AwayFromZero);
            var newTotal = Math.Round(newTaxable + newGst + newBed, 2, MidpointRounding.AwayFromZero);

            await using var upd = new SqlCommand(@"
UPDATE dbo.payments
SET ArrivalDate=@arrival,DepartureDate=@departure,Nights=@nights,
    rate=@rate,charge=@rate,GST=@gst,Bed=@bed,totalamount=@total
WHERE ID=@id AND hotel_id=@hotel AND reg_id=@reg;", cn, tx);
            upd.Parameters.Add("@arrival", SqlDbType.VarChar, 50).Value = FmtLegacyDate(rowArrival);
            upd.Parameters.Add("@departure", SqlDbType.VarChar, 50).Value = FmtLegacyDate(rowDeparture);
            upd.Parameters.Add("@nights", SqlDbType.Int).Value = rowNewNights;
            upd.Parameters.Add("@rate", SqlDbType.Decimal).Value = newBase;
            upd.Parameters.Add("@gst", SqlDbType.Decimal).Value = newGst;
            upd.Parameters.Add("@bed", SqlDbType.Decimal).Value = newBed;
            upd.Parameters.Add("@total", SqlDbType.Decimal).Value = newTotal;
            upd.Parameters.Add("@id", SqlDbType.Int).Value = row.Id;
            upd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            upd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
            await upd.ExecuteNonQueryAsync(ct);
        }

        try
        {
            await using var delRates = new SqlCommand(@"
DELETE FROM dbo.NewReservationRate
WHERE hotel_id=@hotel AND reg_id=@reg AND (rate_date<@arrival OR rate_date>=@departure);", cn, tx);
            delRates.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            delRates.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
            delRates.Parameters.Add("@arrival", SqlDbType.Date).Value = newArrival.Date;
            delRates.Parameters.Add("@departure", SqlDbType.Date).Value = newDeparture.Date;
            await delRates.ExecuteNonQueryAsync(ct);
        }
        catch (SqlException ex) { _logger.LogDebug(ex, "Unable to trim nightly rate snapshot after date move."); }

        await SyncDateChangeMasterDatesAsync(cn, tx, hotelId, regId, ct);
        return new DateChangeOutcome { CategoryId = categoryIds.Count == 1 ? categoryIds.First() : string.Empty };
    }

    private async Task SyncDateChangeMasterDatesAsync(
        SqlConnection cn, SqlTransaction tx, string hotelId, string regId, CancellationToken ct)
    {
        await using var cmd = new SqlCommand(@"
DECLARE @minArr date,@maxDep date;
SELECT
    @minArr=MIN(COALESCE(TRY_CONVERT(date,ArrivalDate,110),TRY_CONVERT(date,ArrivalDate,23),TRY_CONVERT(date,ArrivalDate,101),TRY_CONVERT(date,ArrivalDate,103),TRY_CONVERT(date,ArrivalDate))),
    @maxDep=MAX(COALESCE(TRY_CONVERT(date,DepartureDate,110),TRY_CONVERT(date,DepartureDate,23),TRY_CONVERT(date,DepartureDate,101),TRY_CONVERT(date,DepartureDate,103),TRY_CONVERT(date,DepartureDate)))
FROM dbo.payments
WHERE hotel_id=@hotel AND reg_id=@reg AND descr='Room Rent';

IF @minArr IS NOT NULL AND @maxDep IS NOT NULL
BEGIN
    DECLARE @arr varchar(10)=CONVERT(varchar(10),@minArr,110);
    DECLARE @dep varchar(10)=CONVERT(varchar(10),@maxDep,110);
    DECLARE @nights varchar(20)=CONVERT(varchar(20),DATEDIFF(day,@minArr,@maxDep));

    UPDATE dbo.NewReservationsTB
       SET ArrivalDate=@arr,dept_date=@dep,totalnights=@nights
     WHERE hotel_id=@hotel AND reg_id=@reg;
    UPDATE dbo.GuestInformationLogTB
       SET ArrivalDate=@arr,DepartureDate=@dep,totalnights=@nights
     WHERE hotel_id=@hotel AND reg_id=@reg;
    UPDATE dbo.PaymentsUpdateTB
       SET arrival_date=@arr,departure_date=@dep
     WHERE hotel_id=@hotel AND reg_id=@reg;
END;", cn, tx);
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task<StayInfo> GetCurrentStayAsync(SqlConnection cn, string hotelId, string regId, CancellationToken ct, bool checkedOutMasterFirst = false)
    {
        // WebForms parity: the current stay range is derived from Room Rent
        // payment segments first (MIN arrival / MAX departure). This is vital
        // after an Extend operation because the master guest row can lag behind
        // the split payment rows until synchronization finishes.
        if (!checkedOutMasterFirst)
        {
        try
        {
            await using var paymentRange = new SqlCommand(@"
SELECT
    MIN(COALESCE(
        TRY_CONVERT(date, ArrivalDate, 110),
        TRY_CONVERT(date, ArrivalDate, 23),
        TRY_CONVERT(date, ArrivalDate, 101),
        TRY_CONVERT(date, ArrivalDate, 103),
        TRY_CONVERT(date, ArrivalDate)
    )) AS ArrivalDate,
    MAX(COALESCE(
        TRY_CONVERT(date, DepartureDate, 110),
        TRY_CONVERT(date, DepartureDate, 23),
        TRY_CONVERT(date, DepartureDate, 101),
        TRY_CONVERT(date, DepartureDate, 103),
        TRY_CONVERT(date, DepartureDate)
    )) AS DepartureDate
FROM dbo.payments
WHERE hotel_id=@hotel
  AND reg_id=@reg
  AND LTRIM(RTRIM(ISNULL(descr,'')))='Room Rent'
  AND LOWER(LTRIM(RTRIM(ISNULL(res_status,'')))) IN
      ('reservation','reserved','check in','checkin','checked in','provisional');", cn);
            paymentRange.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            paymentRange.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
            await using var rd = await paymentRange.ExecuteReaderAsync(ct);
            if (await rd.ReadAsync(ct))
            {
                var arrival = rd.IsDBNull(0) ? (DateTime?)null : rd.GetDateTime(0).Date;
                var departure = rd.IsDBNull(1) ? (DateTime?)null : rd.GetDateTime(1).Date;
                if (arrival.HasValue && departure.HasValue)
                    return new StayInfo { Arrival = arrival, Departure = departure };
            }
        }
        catch (SqlException ex)
        {
            _logger.LogDebug(ex, "Unable to derive stay range from payment segments; using master rows.");
        }
        }

        var newReservationStaySql = "SELECT TOP 1 ArrivalDate,dept_date AS DepartureDate FROM dbo.NewReservationsTB WHERE hotel_id=@hotel AND reg_id=@reg ORDER BY ID DESC";
        var checkedInStaySql = "SELECT TOP 1 ArrivalDate,DepartureDate FROM dbo.GuestInformationLogTB WHERE hotel_id=@hotel AND reg_id=@reg ORDER BY ID DESC";
        foreach (var sql in checkedOutMasterFirst
            ? new[] { checkedInStaySql, newReservationStaySql }
            : new[] { newReservationStaySql, checkedInStaySql })
        {
            try
            {
                await using var cmd = new SqlCommand(sql, cn);
                cmd.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotelId;
                cmd.Parameters.Add("@reg",SqlDbType.VarChar,50).Value=regId;
                await using var rd=await cmd.ExecuteReaderAsync(ct);
                if(await rd.ReadAsync(ct))
                {
                    var arrival=DateAny(rd,"ArrivalDate");
                    var departure=DateAny(rd,"DepartureDate");
                    if(arrival.HasValue && departure.HasValue)
                        return new StayInfo{Arrival=arrival,Departure=departure};
                }
            }
            catch { }
        }
        return new StayInfo();
    }

    private async Task<List<CheckInChargeRow>> GetRoomRowsAsync(SqlConnection cn, SqlTransaction? tx, string hotelId, string regId, CancellationToken ct)
    {
        var list = new List<CheckInChargeRow>();
        await using var cmd = new SqlCommand("SELECT * FROM dbo.payments WHERE hotel_id=@hotel AND reg_id=@reg AND descr='Room Rent' ORDER BY ID", cn, tx);
        cmd.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotelId; cmd.Parameters.Add("@reg",SqlDbType.VarChar,50).Value=regId;
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while(await rd.ReadAsync(ct)) list.Add(MapChargeRow(rd));
        return list;
    }

    private async Task<CheckInChargeRow?> GetChargeRowAsync(SqlConnection cn, SqlTransaction? tx, string hotelId, string regId, int id, CancellationToken ct, bool ignoreReg=false)
    {
        var sql = "SELECT TOP 1 * FROM dbo.payments WHERE hotel_id=@hotel AND ID=@id" + (ignoreReg || string.IsNullOrWhiteSpace(regId) ? "" : " AND reg_id=@reg") + ";";
        await using var cmd = new SqlCommand(sql, cn, tx);
        cmd.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotelId; cmd.Parameters.Add("@id",SqlDbType.Int).Value=id;
        if(!ignoreReg && !string.IsNullOrWhiteSpace(regId)) cmd.Parameters.Add("@reg",SqlDbType.VarChar,50).Value=regId;
        await using var rd=await cmd.ExecuteReaderAsync(ct); return await rd.ReadAsync(ct)?MapChargeRow(rd):null;
    }

    private static CheckInChargeRow MapChargeRow(SqlDataReader rd) => new()
    {
        Id=I(rd,"ID"),Description=S(rd,"descr"),Category=S(rd,"Type"),CategoryId=S(rd,"category_id"),TypeValue=S(rd,"Type"),DeductionInfo=S(rd,"deductioninfo"),RoomNo=S(rd,"room_no"),
        RoomAdults=I(rd,"room_adults"),RoomChildren=I(rd,"room_children"),RoomInfants=I(rd,"room_infants"),
        RatePlanId=S(rd,"rateplan"),RatePlanName=S(rd,"rateplanname"),GuestName=S(rd,"guestname"),ArrivalDate=DateAny(rd,"ArrivalDate"),DepartureDate=DateAny(rd,"DepartureDate"),
        Rate=M(rd,"Rate"),Charge=M(rd,"Charge"),Discount=M(rd,"discount"),Gst=M(rd,"GST"),BedTax=M(rd,"Bed"),Nights=M(rd,"Nights"),TotalAmount=M(rd,"totalamount"),ReservationStatus=S(rd,"res_status")
    };

    private sealed class RoomOccupancyLimits
    {
        public string CategoryId { get; init; } = string.Empty;
        public int Adults { get; init; }
        public int Children { get; init; }
        public int Infants { get; init; }
    }

    private async Task<RoomOccupancyLimits?> GetRoomOccupancyLimitsAsync(
        SqlConnection cn, SqlTransaction? tx, string hotelId, string? categoryId, string? categoryName, CancellationToken ct)
    {
        await using var cmd = new SqlCommand(@"
SELECT TOP (1)
    CONVERT(varchar(100),ISNULL(localcategoryid,'')) AS localcategoryid,
    ISNULL(TRY_CONVERT(int,Adult_Spaces),0) AS Adult_Spaces,
    ISNULL(TRY_CONVERT(int,Children_Spaces),0) AS Children_Spaces,
    ISNULL(TRY_CONVERT(int,Cot_Spaces),0) AS Cot_Spaces
FROM dbo.create_room
WHERE hotel_id=@hotel
  AND LTRIM(RTRIM(ISNULL(category,'')))='Room Rent'
  AND
  (
      (@categoryId<>'' AND
       (LTRIM(RTRIM(ISNULL(CONVERT(varchar(100),localcategoryid),'')))=@categoryId
        OR LTRIM(RTRIM(ISNULL(CONVERT(varchar(100),category_id),'')))=@categoryId))
      OR LTRIM(RTRIM(ISNULL(description,'')))=@categoryName
  )
ORDER BY CASE
           WHEN @categoryId<>'' AND LTRIM(RTRIM(ISNULL(CONVERT(varchar(100),localcategoryid),'')))=@categoryId THEN 0
           WHEN @categoryId<>'' AND LTRIM(RTRIM(ISNULL(CONVERT(varchar(100),category_id),'')))=@categoryId THEN 1
           ELSE 2
         END;", cn, tx);
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@categoryId", SqlDbType.VarChar, 100).Value = (categoryId ?? string.Empty).Trim();
        cmd.Parameters.Add("@categoryName", SqlDbType.VarChar, 150).Value = (categoryName ?? string.Empty).Trim();
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        if (!await rd.ReadAsync(ct)) return null;
        return new RoomOccupancyLimits
        {
            CategoryId = S(rd, "localcategoryid"),
            Adults = Math.Max(0, I(rd, "Adult_Spaces")),
            Children = Math.Max(0, I(rd, "Children_Spaces")),
            Infants = Math.Max(0, I(rd, "Cot_Spaces"))
        };
    }

    private async Task SyncMasterGuestCountsFromRoomOccupancyAsync(
        SqlConnection cn, SqlTransaction tx, string hotelId, string regId, CancellationToken ct)
    {
        // A stay extension may create another payments row for the same physical room.
        // Collapse those segments by room number before calculating compatibility totals
        // so the guest-level NumberOfAdults / NumberOfMinors is not double counted.
        await using var cmd = new SqlCommand(@"
DECLARE @adults int = 0, @minors int = 0;
;WITH RoomOccupancy AS
(
    SELECT
        Adults = MAX(ISNULL(room_adults,0)),
        Children = MAX(ISNULL(room_children,0)),
        Infants = MAX(ISNULL(room_infants,0)),
        RoomCount = MAX(CASE WHEN TRY_CONVERT(int,NumberOfRoom)>0 THEN TRY_CONVERT(int,NumberOfRoom) ELSE 1 END)
    FROM dbo.payments
    WHERE hotel_id=@hotel AND reg_id=@reg AND LTRIM(RTRIM(ISNULL(descr,'')))='Room Rent'
    GROUP BY NULLIF(LTRIM(RTRIM(ISNULL(room_no,''))),'')
)
SELECT
    @adults = ISNULL(SUM(Adults * RoomCount),0),
    @minors = ISNULL(SUM((Children + Infants) * RoomCount),0)
FROM RoomOccupancy;

UPDATE dbo.GuestInformationLogTB
SET NumberOfAdults=@adults, NumberOfMinors=@minors
WHERE hotel_id=@hotel AND reg_id=@reg;

UPDATE dbo.NewReservationsTB
SET number_of_adult=@adults, number_of_minor=@minors
WHERE hotel_id=@hotel AND reg_id=@reg;", cn, tx);
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task<bool> IsRoomAvailableAsync(SqlConnection cn, SqlTransaction? tx, string hotelId, string category, string roomNo, DateTime arrival, DateTime departure, string? regId, CancellationToken ct)
    {
        if(string.IsNullOrWhiteSpace(roomNo) || departure.Date<=arrival.Date) return false;
        await using var cmd = new SqlCommand(@"
SELECT CASE WHEN EXISTS
(
 SELECT 1 FROM dbo.payments p
 WHERE p.hotel_id=@hotel AND LTRIM(RTRIM(ISNULL(p.room_no,'')))=@room
 AND ISNULL(p.descr,'')='Room Rent' AND (@reg='' OR p.reg_id<>@reg)
 AND LOWER(LTRIM(RTRIM(ISNULL(p.res_status,'')))) NOT IN ('cancelled','canceled','check out','checked out','checkout')
 AND TRY_CONVERT(date,p.ArrivalDate)<@departure AND @arrival<TRY_CONVERT(date,p.DepartureDate)
) THEN 0 ELSE 1 END;", cn, tx);
        cmd.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotelId; cmd.Parameters.Add("@room",SqlDbType.VarChar,50).Value=roomNo.Trim();
        cmd.Parameters.Add("@reg",SqlDbType.VarChar,50).Value=regId?.Trim()??string.Empty; cmd.Parameters.Add("@arrival",SqlDbType.Date).Value=arrival.Date; cmd.Parameters.Add("@departure",SqlDbType.Date).Value=departure.Date;
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct),CultureInfo.InvariantCulture)==1;
    }

    private async Task<IReadOnlyList<LookupOption>> GetRoomsInternalAsync(SqlConnection cn, SqlTransaction? tx, string hotelId, string category, DateTime arrival, DateTime departure, string regId, bool allowDirty, string currentRoom, CancellationToken ct)
    {
        var list=new List<LookupOption>();
        await using var cmd=new SqlCommand(@"
SELECT DISTINCT r.room_no,ISNULL(r.room_status,'') room_status,ISNULL(r.category_id,'') category_id,ISNULL(r.room_category,'') room_category
FROM dbo.RoomsTB r
WHERE r.Hotel_id=@hotel AND (@category='' OR r.room_category=@category)
AND (@allowDirty=1 OR LOWER(LTRIM(RTRIM(ISNULL(r.room_status,''))))<>'dirty')
AND (r.room_no=@current OR NOT EXISTS
 (SELECT 1 FROM dbo.payments p WHERE p.hotel_id=@hotel AND p.room_no=r.room_no AND p.descr='Room Rent' AND (@reg='' OR p.reg_id<>@reg)
  AND LOWER(LTRIM(RTRIM(ISNULL(p.res_status,'')))) NOT IN ('cancelled','canceled','check out','checked out','checkout')
  AND TRY_CONVERT(date,p.ArrivalDate)<@departure AND @arrival<TRY_CONVERT(date,p.DepartureDate)))
ORDER BY TRY_CONVERT(int,r.room_no),r.room_no;",cn,tx);
        cmd.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotelId; cmd.Parameters.Add("@category",SqlDbType.VarChar,150).Value=category??string.Empty;
        cmd.Parameters.Add("@allowDirty",SqlDbType.Bit).Value=allowDirty; cmd.Parameters.Add("@current",SqlDbType.VarChar,50).Value=currentRoom??string.Empty; cmd.Parameters.Add("@reg",SqlDbType.VarChar,50).Value=regId??string.Empty;
        cmd.Parameters.Add("@arrival",SqlDbType.Date).Value=arrival.Date; cmd.Parameters.Add("@departure",SqlDbType.Date).Value=departure.Date;
        await using var rd=await cmd.ExecuteReaderAsync(ct); while(await rd.ReadAsync(ct)){var room=S(rd,"room_no");list.Add(new LookupOption{Value=room,Text=room,Meta=S(rd,"room_status"),Meta2=S(rd,"room_category")});}
        return list;
    }

    private async Task<IReadOnlyList<LookupOption>> GetRoomChangeOptionsInternalAsync(
        SqlConnection cn, SqlTransaction? tx, string hotelId, string regId, int paymentId,
        string category, string currentRoom, DateTime arrival, DateTime departure,
        bool allowDirty, CancellationToken ct)
    {
        var list = new List<LookupOption>();
        await using var cmd = new SqlCommand(@"
;WITH candidates AS
(
    SELECT DISTINCT
        LTRIM(RTRIM(CONVERT(varchar(100),r.room_no))) AS room_no,
        ISNULL(r.room_status,'') AS room_status,
        ISNULL(CONVERT(varchar(100),r.category_id),'') AS category_id
    FROM dbo.RoomsTB r
    LEFT JOIN dbo.RoomBlocksTB rb
      ON CONVERT(varchar(50),rb.HotelID)=CONVERT(varchar(50),r.Hotel_id)
     AND LTRIM(RTRIM(CONVERT(varchar(100),rb.RoomNo)))=LTRIM(RTRIM(CONVERT(varchar(100),r.room_no)))
     AND ISNULL(rb.IsActive,0)=1
     AND COALESCE(TRY_CONVERT(date,rb.BlockStartDate,110),TRY_CONVERT(date,rb.BlockStartDate,101),TRY_CONVERT(date,rb.BlockStartDate,103),TRY_CONVERT(date,rb.BlockStartDate))<@departure
     AND @arrival<DATEADD(day,1,COALESCE(TRY_CONVERT(date,rb.BlockEndDate,110),TRY_CONVERT(date,rb.BlockEndDate,101),TRY_CONVERT(date,rb.BlockEndDate,103),TRY_CONVERT(date,rb.BlockEndDate),CONVERT(date,'9999-12-30')))
    WHERE CONVERT(varchar(50),r.Hotel_id)=@hotel
      AND LOWER(LTRIM(RTRIM(ISNULL(r.room_category,''))))=LOWER(LTRIM(RTRIM(@category)))
      AND NULLIF(LTRIM(RTRIM(CONVERT(varchar(100),r.room_no))),'') IS NOT NULL
      AND LTRIM(RTRIM(CONVERT(varchar(100),r.room_no)))<>LTRIM(RTRIM(@currentRoom))
      AND rb.BlockID IS NULL
)
SELECT c.room_no,c.room_status,c.category_id
FROM candidates c
WHERE
    NOT EXISTS
    (
        SELECT 1
        FROM dbo.payments p
        INNER JOIN dbo.GuestInformationLogTB gi
          ON LTRIM(RTRIM(CONVERT(varchar(100),gi.reg_id)))=LTRIM(RTRIM(CONVERT(varchar(100),p.reg_id)))
         AND CONVERT(varchar(50),gi.hotel_id)=CONVERT(varchar(50),p.hotel_id)
        WHERE CONVERT(varchar(50),p.hotel_id)=@hotel
          AND p.ID<>@paymentId
          AND LOWER(LTRIM(RTRIM(ISNULL(p.descr,''))))='room rent'
          AND LOWER(LTRIM(RTRIM(ISNULL(p.res_status,'')))) IN
              ('check in','checkin','checked in','reservation')
          AND LTRIM(RTRIM(CONVERT(varchar(100),p.room_no)))=LTRIM(RTRIM(c.room_no))
          AND COALESCE(TRY_CONVERT(date,p.ArrivalDate,110),TRY_CONVERT(date,p.ArrivalDate,101),TRY_CONVERT(date,p.ArrivalDate,103),TRY_CONVERT(date,p.ArrivalDate))<@departure
          AND @arrival<COALESCE(TRY_CONVERT(date,p.DepartureDate,110),TRY_CONVERT(date,p.DepartureDate,101),TRY_CONVERT(date,p.DepartureDate,103),TRY_CONVERT(date,p.DepartureDate))
    )
    AND NOT EXISTS
    (
        SELECT 1
        FROM dbo.payments p
        INNER JOIN dbo.NewReservationsTB nr
          ON LTRIM(RTRIM(CONVERT(varchar(100),nr.reg_id)))=LTRIM(RTRIM(CONVERT(varchar(100),p.reg_id)))
         AND CONVERT(varchar(50),nr.hotel_id)=CONVERT(varchar(50),p.hotel_id)
        WHERE CONVERT(varchar(50),p.hotel_id)=@hotel
          AND p.ID<>@paymentId
          AND LOWER(LTRIM(RTRIM(ISNULL(p.descr,''))))='room rent'
          AND LOWER(LTRIM(RTRIM(ISNULL(p.res_status,'')))) IN
              ('check in','checkin','checked in','reservation')
          AND LTRIM(RTRIM(CONVERT(varchar(100),p.room_no)))=LTRIM(RTRIM(c.room_no))
          AND COALESCE(TRY_CONVERT(date,p.ArrivalDate,110),TRY_CONVERT(date,p.ArrivalDate,101),TRY_CONVERT(date,p.ArrivalDate,103),TRY_CONVERT(date,p.ArrivalDate))<@departure
          AND @arrival<COALESCE(TRY_CONVERT(date,p.DepartureDate,110),TRY_CONVERT(date,p.DepartureDate,101),TRY_CONVERT(date,p.DepartureDate,103),TRY_CONVERT(date,p.DepartureDate))
    )
ORDER BY TRY_CONVERT(int,c.room_no),c.room_no;", cn, tx);
        cmd.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotelId;
        cmd.Parameters.Add("@reg",SqlDbType.VarChar,50).Value=regId??string.Empty;
        cmd.Parameters.Add("@paymentId",SqlDbType.Int).Value=paymentId;
        cmd.Parameters.Add("@category",SqlDbType.VarChar,150).Value=category??string.Empty;
        cmd.Parameters.Add("@currentRoom",SqlDbType.VarChar,50).Value=currentRoom??string.Empty;
        cmd.Parameters.Add("@allowDirty",SqlDbType.Bit).Value=allowDirty;
        cmd.Parameters.Add("@arrival",SqlDbType.Date).Value=arrival.Date;
        cmd.Parameters.Add("@departure",SqlDbType.Date).Value=departure.Date;
        await using var rd=await cmd.ExecuteReaderAsync(ct);
        while(await rd.ReadAsync(ct))
        {
            var room=S(rd,"room_no");
            if(room.Length==0) continue;
            list.Add(new LookupOption{Value=room,Text=room,Meta=S(rd,"room_status"),Meta2=S(rd,"category_id")});
        }
        return list;
    }

    private async Task<string> GetRoomLocalCategoryIdAsync(
        SqlConnection cn, SqlTransaction? tx, string hotelId, string roomNo, string categoryName, CancellationToken ct)
    {
        try
        {
            await using var cmd=new SqlCommand(@"
SELECT TOP (1) COALESCE(
    NULLIF(LTRIM(RTRIM(CONVERT(varchar(100),rt.localcategoryid))),''),
    NULLIF(LTRIM(RTRIM(CONVERT(varchar(100),rt.category_id))),''),
    NULLIF(LTRIM(RTRIM(CONVERT(varchar(100),cr.localcategoryid))),'')
)
FROM dbo.RoomsTB rt
LEFT JOIN dbo.create_room cr
  ON CONVERT(varchar(50),cr.hotel_id)=CONVERT(varchar(50),rt.Hotel_id)
 AND LTRIM(RTRIM(ISNULL(cr.description,'')))=LTRIM(RTRIM(ISNULL(rt.room_category,'')))
 AND LTRIM(RTRIM(ISNULL(cr.category,'')))='Room Rent'
WHERE CONVERT(varchar(50),rt.Hotel_id)=@hotel
  AND LTRIM(RTRIM(ISNULL(rt.room_no,'')))=@room
  AND (@category='' OR LTRIM(RTRIM(ISNULL(rt.room_category,'')))=@category);",cn,tx);
            cmd.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotelId;
            cmd.Parameters.Add("@room",SqlDbType.VarChar,50).Value=roomNo??string.Empty;
            cmd.Parameters.Add("@category",SqlDbType.VarChar,150).Value=categoryName??string.Empty;
            return Convert.ToString(await cmd.ExecuteScalarAsync(ct))?.Trim()??string.Empty;
        }
        catch
        {
            return await GetCategoryIdInternalAsync(cn,tx,hotelId,categoryName,ct);
        }
    }

    private async Task InsertRoomChangeLogAsync(
        SqlConnection cn, SqlTransaction tx, string hotelId, string regId,
        string oldCatId, string newCatId, string categoryName,
        string oldRoomNo, string newRoomNo, string userId, string userName,
        string ip, string remarks, CancellationToken ct)
    {
        var now=_hotelClock.GetHotelNow(hotelId);
        await using var cmd=new SqlCommand(@"
IF OBJECT_ID('dbo.RoomChangeLogTB','U') IS NOT NULL
BEGIN
 INSERT INTO dbo.RoomChangeLogTB
 (ActionType,LogDate,LogTime,HotelID,RegID,OldCategoryId,NewCategoryId,OldCategoryName,NewCategoryName,OldRoomNo,NewRoomNo,UserId,username,SystemName,IPAddress,Remarks)
 VALUES('CHANGE',@logDate,@logTime,@hotel,@reg,@oldCatId,@newCatId,@category,@category,@oldRoom,@newRoom,@userId,@userName,@systemName,@ip,@remarks);
END;",cn,tx);
        cmd.Parameters.Add("@logDate",SqlDbType.VarChar,20).Value=now.ToString("MM-dd-yyyy",CultureInfo.InvariantCulture);
        cmd.Parameters.Add("@logTime",SqlDbType.Time).Value=now.TimeOfDay;
        cmd.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotelId;
        cmd.Parameters.Add("@reg",SqlDbType.VarChar,50).Value=regId;
        cmd.Parameters.Add("@oldCatId",SqlDbType.VarChar,100).Value=Db(oldCatId);
        cmd.Parameters.Add("@newCatId",SqlDbType.VarChar,100).Value=Db(newCatId);
        cmd.Parameters.Add("@category",SqlDbType.VarChar,150).Value=Db(categoryName);
        cmd.Parameters.Add("@oldRoom",SqlDbType.VarChar,50).Value=Db(oldRoomNo);
        cmd.Parameters.Add("@newRoom",SqlDbType.VarChar,50).Value=Db(newRoomNo);
        cmd.Parameters.Add("@userId",SqlDbType.VarChar,100).Value=Db(userId);
        cmd.Parameters.Add("@userName",SqlDbType.VarChar,150).Value=Db(userName);
        cmd.Parameters.Add("@systemName",SqlDbType.VarChar,150).Value=Environment.MachineName;
        cmd.Parameters.Add("@ip",SqlDbType.VarChar,64).Value=Db(ip);
        cmd.Parameters.Add("@remarks",SqlDbType.VarChar,1000).Value=Db(remarks);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task<string> GetRoomCategoryAsync(SqlConnection cn, SqlTransaction? tx, string hotelId, string roomNo, CancellationToken ct)
    {
        await using var cmd=new SqlCommand("SELECT TOP 1 room_category FROM dbo.RoomsTB WHERE Hotel_id=@hotel AND room_no=@room",cn,tx);
        cmd.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotelId;cmd.Parameters.Add("@room",SqlDbType.VarChar,50).Value=roomNo;
        return Convert.ToString(await cmd.ExecuteScalarAsync(ct))?.Trim()??string.Empty;
    }

    private async Task<string> GetCategoryIdAsync(string hotelId, string category, CancellationToken ct)
    {
        await using var cn=new SqlConnection(_connectionString);await cn.OpenAsync(ct);return await GetCategoryIdInternalAsync(cn,null,hotelId,category,ct);
    }

    private async Task<string> GetCategoryIdInternalAsync(SqlConnection cn, SqlTransaction? tx, string hotelId, string category, CancellationToken ct)
    {
        foreach(var sql in new[]{"SELECT TOP 1 category_id FROM dbo.RoomsTB WHERE Hotel_id=@hotel AND room_category=@category","SELECT TOP 1 localcategoryid FROM dbo.create_room WHERE hotel_id=@hotel AND description=@category"})
        {
            try{await using var cmd=new SqlCommand(sql,cn,tx);cmd.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotelId;cmd.Parameters.Add("@category",SqlDbType.VarChar,150).Value=category??string.Empty;var v=Convert.ToString(await cmd.ExecuteScalarAsync(ct))?.Trim();if(!string.IsNullOrWhiteSpace(v))return v;}catch{}
        }
        return string.Empty;
    }

    private async Task<string> GetRegIdForPaymentAsync(SqlConnection cn,int paymentId,CancellationToken ct)
    {
        await using var cmd=new SqlCommand("SELECT TOP 1 reg_id FROM dbo.payments WHERE ID=@id",cn);cmd.Parameters.Add("@id",SqlDbType.Int).Value=paymentId;
        return Convert.ToString(await cmd.ExecuteScalarAsync(ct))?.Trim()??string.Empty;
    }

    private async Task<RateQuoteResult> GetRateQuoteInternalAsync(SqlConnection cn,SqlTransaction? tx,string hotelId,RateQuoteRequest request,CancellationToken ct)
    {
        if(request.DepartureDate<=request.ArrivalDate)return new RateQuoteResult();
        if(request.MonthWise)return new RateQuoteResult{StayUnit="Months",StayCount=CalculateMonthCount(request.ArrivalDate,request.DepartureDate),Total=Math.Round(request.MonthlyRate*CalculateMonthCount(request.ArrivalDate,request.DepartureDate),2)};
        var result=new RateQuoteResult{StayUnit="Nights"};
        var last=request.DepartureDate.Date.AddDays(-1);
        await using var cmd=new SqlCommand(@"
DECLARE @d date=@arrival;
WHILE @d<=@last
BEGIN
 SELECT @d [date],COALESCE(
   (SELECT TOP 1 TRY_CONVERT(decimal(18,2),rate) FROM dbo.NewReservationRate WHERE hotel_id=@hotel AND reg_id=@reg AND rate_date=@d AND plan_name=@plan AND (category_id=@category OR @category='')),
   (SELECT TOP 1 TRY_CONVERT(decimal(18,2),rate) FROM dbo.datesrates WHERE hotel_id=@hotel AND [date]=@d AND planid=@plan AND (category_id=@category OR @category='')),
   (SELECT TOP 1 TRY_CONVERT(decimal(18,2),rate) FROM dbo.category_plan WHERE hotel_id=@hotel AND localplanid=@plan AND (category_id=@category OR category=@category)),0) [rate];
 SET @d=DATEADD(day,1,@d);
END",cn,tx);
        cmd.Parameters.Add("@arrival",SqlDbType.Date).Value=request.ArrivalDate.Date;cmd.Parameters.Add("@last",SqlDbType.Date).Value=last;cmd.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotelId;
        cmd.Parameters.Add("@reg",SqlDbType.VarChar,50).Value=request.RegId??string.Empty;cmd.Parameters.Add("@plan",SqlDbType.VarChar,100).Value=request.PlanId??string.Empty;cmd.Parameters.Add("@category",SqlDbType.VarChar,100).Value=request.CategoryId??string.Empty;
        await using var rd=await cmd.ExecuteReaderAsync(ct);do{while(await rd.ReadAsync(ct)){var d=DateAny(rd,"date")??request.ArrivalDate;var rate=M(rd,"rate");result.Rates.Add(new DailyRateRow{Date=d,Rate=rate,Source="legacy"});result.Total+=rate;}}while(await rd.NextResultAsync(ct));
        result.StayCount=result.Rates.Count;result.Total=Math.Round(result.Total,2);return result;
    }

    private async Task StoreRateSnapshotAsync(
        SqlConnection cn, SqlTransaction tx, string hotelId, string regId, string categoryId,
        string planId, RateQuoteResult quote, CancellationToken ct)
    {
        if (quote?.Rates == null || quote.Rates.Count == 0) return;

        // The old implementation sent one UPDATE/INSERT command to SQL Server per night.
        // A six-night room therefore cost six network round trips just to persist the rate
        // snapshot. Send the dates/rates as one parameterized batch (chunked safely below
        // SQL Server's parameter limit) while preserving the exact upsert semantics.
        const int batchSize = 500;
        for (var offset = 0; offset < quote.Rates.Count; offset += batchSize)
        {
            var batch = quote.Rates.Skip(offset).Take(batchSize).ToList();
            var sql = new StringBuilder();
            sql.AppendLine("DECLARE @src TABLE(rate_date date NOT NULL, rate decimal(18,2) NOT NULL);");
            sql.Append("INSERT INTO @src(rate_date,rate) VALUES ");
            for (var i = 0; i < batch.Count; i++)
            {
                if (i > 0) sql.Append(',');
                sql.Append($"(@d{i},@r{i})");
            }
            sql.AppendLine(";");
            sql.AppendLine(@"
UPDATE target
SET target.rate = src.rate
FROM dbo.NewReservationRate target
INNER JOIN @src src ON src.rate_date = target.rate_date
WHERE target.hotel_id=@hotel AND target.reg_id=@reg
  AND target.plan_name=@plan AND target.category_id=@category;

INSERT INTO dbo.NewReservationRate(reg_id,rate_date,rate,hotel_id,plan_name,category_id)
SELECT @reg,src.rate_date,src.rate,@hotel,@plan,@category
FROM @src src
WHERE NOT EXISTS
(
    SELECT 1
    FROM dbo.NewReservationRate target
    WHERE target.hotel_id=@hotel AND target.reg_id=@reg
      AND target.rate_date=src.rate_date AND target.plan_name=@plan
      AND target.category_id=@category
);");

            await using var cmd = new SqlCommand(sql.ToString(), cn, tx) { CommandTimeout = 15 };
            cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
            cmd.Parameters.Add("@plan", SqlDbType.VarChar, 100).Value = planId ?? string.Empty;
            cmd.Parameters.Add("@category", SqlDbType.VarChar, 100).Value = categoryId ?? string.Empty;
            for (var i = 0; i < batch.Count; i++)
            {
                cmd.Parameters.Add($"@d{i}", SqlDbType.Date).Value = batch[i].Date.Date;
                cmd.Parameters.Add($"@r{i}", SqlDbType.Decimal).Value = batch[i].Rate;
            }
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }

    // Only used when recording payment. Cancelled/No-show records may still
    // have an earlier active copy, but their archived status is authoritative.
    private static async Task<string> GetArchivedPaymentStatusAsync(
        SqlConnection cn, SqlTransaction tx, string hotelId, string regId, CancellationToken ct)
    {
        const string sql = @"
SELECT CASE
  WHEN EXISTS(SELECT 1 FROM dbo.CancelledReservationsTB
              WHERE hotel_id=@hotel AND reg_id=@reg) THEN 'Cancelled'
  WHEN EXISTS(SELECT 1 FROM dbo.NoShowTB
              WHERE hotel_id=@hotel AND reg_id=@reg) THEN 'No Show'
  ELSE '' END;";
        await using var cmd = new SqlCommand(sql, cn, tx);
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
        return Convert.ToString(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) ?? string.Empty;
    }

    private async Task<GuestSummary?> GetGuestSummaryAsync(SqlConnection cn,SqlTransaction? tx,string hotelId,string regId,CancellationToken ct)
    {
        foreach(var sql in new[]{
            "SELECT TOP 1 * FROM dbo.GuestInformationLogTB WHERE hotel_id=@hotel AND reg_id=@reg ORDER BY ID DESC",
            "SELECT TOP 1 * FROM dbo.NewReservationsTB WHERE hotel_id=@hotel AND reg_id=@reg ORDER BY ID DESC",
            // Cancelled and no-show reservations remain eligible for outstanding payments.
            // Use their archived guest details if the original active row is gone.
            "SELECT TOP 1 * FROM dbo.CancelledReservationsTB WHERE hotel_id=@hotel AND reg_id=@reg ORDER BY ID DESC",
            "SELECT TOP 1 * FROM dbo.NoShowTB WHERE hotel_id=@hotel AND reg_id=@reg ORDER BY ID DESC"})
        {
            try
            {
                await using var cmd=new SqlCommand(sql,cn,tx);cmd.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotelId;cmd.Parameters.Add("@reg",SqlDbType.VarChar,50).Value=regId;
                await using var rd=await cmd.ExecuteReaderAsync(ct);if(await rd.ReadAsync(ct))
                {
                    var dep=DateAny(rd,"DepartureDate")??DateAny(rd,"dept_date");
                    var arr=DateAny(rd,"ArrivalDate");
                    return new GuestSummary{Name=(S(rd,"GuestName")+" "+S(rd,"LastName")).Trim(),Phone=S(rd,"PhoneNo"),Email=S(rd,"Email"),Arrival=arr.HasValue?FmtLegacyDate(arr.Value):S(rd,"ArrivalDate"),Departure=dep.HasValue?FmtLegacyDate(dep.Value):S(rd,"DepartureDate"),VisitId=string.IsNullOrWhiteSpace(S(rd,"visit_id"))?S(rd,"ID"):S(rd,"visit_id"),Status=sql.Contains("CancelledReservationsTB", StringComparison.Ordinal)
                        ? "Cancelled" : sql.Contains("NoShowTB", StringComparison.Ordinal)
                        ? "No Show" : S(rd,"res_status"),Complementary=S(rd,"Complementary").Equals("Yes",StringComparison.OrdinalIgnoreCase)||B(rd,"Complementary")};
                }
            }
            catch { }
        }
        return null;
    }

    private async Task<string> GetReservationStatusAsync(SqlConnection cn,SqlTransaction? tx,string hotelId,string regId,CancellationToken ct)
    {
        await using var cmd=new SqlCommand(@"
SELECT TOP (1) res_status FROM
(
 SELECT ISNULL(LTRIM(RTRIM(res_status)),'') res_status,0 ord,ID rid FROM dbo.GuestInformationLogTB WHERE hotel_id=@hotel AND reg_id=@reg
 UNION ALL
 SELECT ISNULL(LTRIM(RTRIM(res_status)),'') res_status,1 ord,ID rid FROM dbo.NewReservationsTB WHERE hotel_id=@hotel AND reg_id=@reg
) x WHERE ISNULL(res_status,'')<>'' ORDER BY ord,rid DESC;",cn,tx);
        cmd.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotelId;cmd.Parameters.Add("@reg",SqlDbType.VarChar,50).Value=regId;
        return Convert.ToString(await cmd.ExecuteScalarAsync(ct))?.Trim()??string.Empty;
    }

    private async Task<string> GetVisitIdAsync(SqlConnection cn,SqlTransaction? tx,string hotelId,string regId,CancellationToken ct)
    {
        await using var cmd=new SqlCommand(@"
SELECT TOP 1 visit_id FROM dbo.GuestInformationLogTB WHERE hotel_id=@hotel AND reg_id=@reg ORDER BY ID DESC;",cn,tx);
        cmd.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotelId;cmd.Parameters.Add("@reg",SqlDbType.VarChar,50).Value=regId;
        var v=Convert.ToString(await cmd.ExecuteScalarAsync(ct))?.Trim()??string.Empty;
        if(v.Length>0)return v;
        // Legacy NewReservationsTB has no visit_id column. WebForms uses its row ID
        // as the reservation-side visit fallback until GuestInformationLogTB exists.
        try{await using var nr=new SqlCommand("SELECT TOP 1 CONVERT(varchar(50),ID) FROM dbo.NewReservationsTB WHERE hotel_id=@hotel AND reg_id=@reg ORDER BY ID DESC",cn,tx);nr.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotelId;nr.Parameters.Add("@reg",SqlDbType.VarChar,50).Value=regId;return Convert.ToString(await nr.ExecuteScalarAsync(ct))?.Trim()??string.Empty;}catch{return string.Empty;}
    }

    private async Task<bool> GuestLogExistsAsync(SqlConnection cn,SqlTransaction tx,string hotelId,string regId,CancellationToken ct)
    {
        await using var cmd=new SqlCommand("SELECT COUNT(*) FROM dbo.GuestInformationLogTB WHERE hotel_id=@hotel AND reg_id=@reg AND LTRIM(RTRIM(ISNULL(res_status,''))) IN ('reservation','check in','checked in','checkin')",cn,tx);
        cmd.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotelId;cmd.Parameters.Add("@reg",SqlDbType.VarChar,50).Value=regId;
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct),CultureInfo.InvariantCulture)>0;
    }

    private async Task<decimal> GetRoomSecurityBalanceAsync(SqlConnection cn,SqlTransaction? tx,string hotelId,string regId,CancellationToken ct)
    {
        try
        {
            await using var cmd=new SqlCommand("SELECT ISNULL(SUM(ISNULL(TRY_CONVERT(decimal(18,2),security),0)),0) FROM dbo.RoomSecurityTB WHERE hotel_id=@hotel AND reg_id=@reg",cn,tx);
            cmd.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotelId;cmd.Parameters.Add("@reg",SqlDbType.VarChar,50).Value=regId;
            return Math.Max(0m,DbDecimal(await cmd.ExecuteScalarAsync(ct)));
        }
        catch{return 0m;}
    }

    private async Task InsertSecurityDeductionFinancialRowsAsync(
        SqlConnection cn, SqlTransaction tx, string hotelId, string regId, string visitId,
        string userId, string userName, string ip, decimal deductionAmount,
        string paymentIntentId, string chargeId, CancellationToken ct)
    {
        if (deductionAmount <= 0m) return;

        var now = _hotelClock.GetHotelNow(hotelId);
        var visit = string.IsNullOrWhiteSpace(visitId)
            ? await GetVisitIdAsync(cn, tx, hotelId, regId, ct)
            : visitId.Trim();
        var sourceMethod = (!string.IsNullOrWhiteSpace(paymentIntentId) || !string.IsNullOrWhiteSpace(chargeId))
            ? "PDQ Security Deduction"
            : "Cash Security Deduction";

        // Same WebForms settlement model: the amount retained from room security
        // becomes an actual reservation charge so it contributes to Grand Total.
        await using (var pay = new SqlCommand(@"
INSERT INTO dbo.payments
(currentdate,deductioninfo,descr,[Type],NumberOfRoom,Rate,Charge,GST,Bed,Nights,totalamount,
 reg_id,payment_status,hid,cb_status,room_no,res_status,hotel_id,ipAddress,systemUser,systemName,discount)
VALUES
(@now,'','Security Deduction','Security Deduction','1',@amount,@amount,0,0,1,@amount,
 @reg,'1',@hotel,'1','','check in',@hotel,@ip,@systemUser,@systemName,0);", cn, tx))
        {
            pay.Parameters.Add("@now", SqlDbType.DateTime).Value = now;
            pay.Parameters.Add("@amount", SqlDbType.Decimal).Value = deductionAmount;
            pay.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
            pay.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            pay.Parameters.Add("@ip", SqlDbType.VarChar, 64).Value = ip ?? string.Empty;
            pay.Parameters.Add("@systemUser", SqlDbType.VarChar, 150).Value = userName ?? string.Empty;
            pay.Parameters.Add("@systemName", SqlDbType.VarChar, 150).Value = Environment.MachineName;
            await pay.ExecuteNonQueryAsync(ct);
        }

        var hasProviderColumns = false;
        await using (var schema = new SqlCommand(@"
SELECT CASE WHEN
       COL_LENGTH('dbo.PaymentsLogTB','PaymentId') IS NOT NULL
   AND COL_LENGTH('dbo.PaymentsLogTB','chargeid') IS NOT NULL
THEN 1 ELSE 0 END;", cn, tx))
        {
            hasProviderColumns = Convert.ToInt32(await schema.ExecuteScalarAsync(ct) ?? 0, CultureInfo.InvariantCulture) == 1;
        }

        var logSql = hasProviderColumns
            ? @"
INSERT INTO dbo.PaymentsLogTB
(reg_id,currentdate,name,grand_total,room_security,payable,paid_amount,remaining_amount,payment_method,status,
 visit_id,user_id,hotel_id,cb_status,systemUser,systemName,ipAddress,PaymentId,chargeid)
VALUES
(@reg,@now,'Security Deduction','0','0','0',@amount,'0',@method,'security_deducted',
 @visit,@user,@hotel,'1',@systemUser,@systemName,@ip,@pi,@charge);"
            : @"
INSERT INTO dbo.PaymentsLogTB
(reg_id,currentdate,name,grand_total,room_security,payable,paid_amount,remaining_amount,payment_method,status,
 visit_id,user_id,hotel_id,cb_status,systemUser,systemName,ipAddress)
VALUES
(@reg,@now,'Security Deduction','0','0','0',@amount,'0',@method,'security_deducted',
 @visit,@user,@hotel,'1',@systemUser,@systemName,@ip);";

        await using (var log = new SqlCommand(logSql, cn, tx))
        {
            log.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
            log.Parameters.Add("@now", SqlDbType.DateTime).Value = now;
            log.Parameters.Add("@amount", SqlDbType.VarChar, 50).Value = deductionAmount.ToString(CultureInfo.InvariantCulture);
            log.Parameters.Add("@method", SqlDbType.VarChar, 100).Value = sourceMethod;
            log.Parameters.Add("@visit", SqlDbType.VarChar, 50).Value = visit;
            log.Parameters.Add("@user", SqlDbType.VarChar, 50).Value = userId ?? string.Empty;
            log.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            log.Parameters.Add("@systemUser", SqlDbType.VarChar, 150).Value = userName ?? string.Empty;
            log.Parameters.Add("@systemName", SqlDbType.VarChar, 150).Value = Environment.MachineName;
            log.Parameters.Add("@ip", SqlDbType.VarChar, 64).Value = ip ?? string.Empty;
            if (hasProviderColumns)
            {
                log.Parameters.Add("@pi", SqlDbType.VarChar, 200).Value = paymentIntentId ?? string.Empty;
                log.Parameters.Add("@charge", SqlDbType.VarChar, 200).Value = chargeId ?? string.Empty;
            }
            await log.ExecuteNonQueryAsync(ct);
        }
    }

    private async Task InsertSecurityMovementInternalAsync(SqlConnection cn,SqlTransaction tx,string hotelId,string userId,string userName,string ip,SecurityMovementRequest request,CancellationToken ct)
    {
        var movement=(request.Movement??"deposit").Trim().ToLowerInvariant();
        var status=movement switch{"refund"=>"refund","deduct"=>"Deduct","deduction"=>"Deduct",_=>"Deposit"};
        var signed=status.Equals("Deposit",StringComparison.OrdinalIgnoreCase)?Math.Abs(request.Amount):-Math.Abs(request.Amount);
        var visit=string.IsNullOrWhiteSpace(request.VisitId)?await GetVisitIdAsync(cn,tx,hotelId,request.RegId,ct):request.VisitId;
        // Manual security must retain its *actual* configured payment method.
        // Do not fall back to the legacy 9-column insert: that silently drops
        // payment_method/note, and the history UI incorrectly displays Cash.
        // Deploy the accompanying idempotent RoomSecurityTB schema migration once.
        var recordedMethod = (request.Method ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(recordedMethod))
            throw new InvalidOperationException("Select a payment method for the room security deposit.");

        await using (var schema = new SqlCommand(@"
SELECT CASE WHEN COL_LENGTH('dbo.RoomSecurityTB', 'payment_method') IS NOT NULL
              AND COL_LENGTH('dbo.RoomSecurityTB', 'payment_intent_id') IS NOT NULL
              AND COL_LENGTH('dbo.RoomSecurityTB', 'charge_id') IS NOT NULL
              AND COL_LENGTH('dbo.RoomSecurityTB', 'note') IS NOT NULL
            THEN 1 ELSE 0 END;", cn, tx))
        {
            var isReady = Convert.ToInt32(await schema.ExecuteScalarAsync(ct) ?? 0, CultureInfo.InvariantCulture) == 1;
            if (!isReady)
                throw new InvalidOperationException(
                    "Room Security payment details cannot be stored because database columns are missing. " +
                    "Apply the RoomSecurityTB payment-method schema update before recording security.");
        }

        await using (var cmd = new SqlCommand(@"
INSERT INTO dbo.RoomSecurityTB
(currentdate,security,status,reg_id,visit_id,hotel_id,systemUser,systemName,ipAddress,
 payment_method,payment_intent_id,charge_id,note)
VALUES
(@date,@security,@status,@reg,@visit,@hotel,@user,@system,@ip,
 @method,@pi,@charge,@note);", cn, tx))
        {
            cmd.Parameters.Add("@date", SqlDbType.VarChar, 50).Value =
                _hotelClock.GetHotelNow(hotelId).ToString("MM-dd-yyyy", CultureInfo.InvariantCulture);
            cmd.Parameters.Add("@security", SqlDbType.Decimal).Value = signed;
            cmd.Parameters.Add("@status", SqlDbType.VarChar, 50).Value = status;
            cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = request.RegId;
            cmd.Parameters.Add("@visit", SqlDbType.VarChar, 50).Value = visit;
            cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            cmd.Parameters.Add("@user", SqlDbType.VarChar, 150).Value = userName;
            cmd.Parameters.Add("@system", SqlDbType.VarChar, 150).Value = Environment.MachineName;
            cmd.Parameters.Add("@ip", SqlDbType.VarChar, 64).Value = ip;
            cmd.Parameters.Add("@method", SqlDbType.VarChar, 100).Value = recordedMethod;
            // A manual deposit has no Stripe PaymentIntent/Charge. Store SQL NULL,
            // not empty text: filtered Stripe-identity indexes must ignore manual payments.
            // A real PaymentIntent remains stored for webhook idempotency.
            cmd.Parameters.Add("@pi", SqlDbType.VarChar, 200).Value =
                string.IsNullOrWhiteSpace(request.PaymentIntentId)
                    ? (object)DBNull.Value : request.PaymentIntentId.Trim();
            cmd.Parameters.Add("@charge", SqlDbType.VarChar, 200).Value =
                string.IsNullOrWhiteSpace(request.ChargeId)
                    ? (object)DBNull.Value : request.ChargeId.Trim();
            cmd.Parameters.Add("@note", SqlDbType.VarChar, 500).Value = request.Note ?? string.Empty;
            await cmd.ExecuteNonQueryAsync(ct);
        }
        try
        {
            var balance=await GetRoomSecurityBalanceAsync(cn,tx,hotelId,request.RegId,ct);
            await using var update=new SqlCommand("UPDATE dbo.PaymentsUpdateTB SET room_security=@security WHERE hotel_id=@hotel AND reg_id=@reg",cn,tx);
            update.Parameters.Add("@security",SqlDbType.Decimal).Value=balance;update.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotelId;update.Parameters.Add("@reg",SqlDbType.VarChar,50).Value=request.RegId;await update.ExecuteNonQueryAsync(ct);
        }
        catch { }
    }

    private async Task<int> InsertPaymentLogInternalAsync(SqlConnection cn,SqlTransaction tx,string hotelId,string userId,string userName,string ip,RecordCheckInPaymentRequest request,GuestSummary guest,CheckInTotals totals,decimal amount,decimal payable,decimal newPaid,decimal remaining,CancellationToken ct, DateTime? effectivePaymentDate = null, string? movementName = null)
    {
        var visit = string.IsNullOrWhiteSpace(request.VisitId) ? guest.VisitId : request.VisitId;
        var now = effectivePaymentDate ?? _hotelClock.GetHotelNow(hotelId);

        // Some PMS databases have the newer Stripe/Clover metadata columns while
        // older installations still have the original WebForms PaymentsLogTB schema.
        // Detect the schema first so normal Cash/Bank payments work in both cases.
        var hasExtendedPaymentColumns = false;
        await using (var schemaCmd = new SqlCommand(@"
SELECT CASE WHEN
       COL_LENGTH('dbo.PaymentsLogTB','PaymentId') IS NOT NULL
   AND COL_LENGTH('dbo.PaymentsLogTB','chargeid') IS NOT NULL
   AND COL_LENGTH('dbo.PaymentsLogTB','receipturl') IS NOT NULL
   AND COL_LENGTH('dbo.PaymentsLogTB','paymentstatus') IS NOT NULL
   AND COL_LENGTH('dbo.PaymentsLogTB','paymessage') IS NOT NULL
THEN 1 ELSE 0 END;", cn, tx))
        {
            hasExtendedPaymentColumns = Convert.ToInt32(await schemaCmd.ExecuteScalarAsync(ct) ?? 0, CultureInfo.InvariantCulture) == 1;
        }

        var sql = hasExtendedPaymentColumns
            ? @"
DECLARE @InsertedPaymentsLogIds TABLE (id int NOT NULL);
INSERT INTO dbo.PaymentsLogTB
(reg_id,arrival_date,departure_date,currentdate,name,grand_total,room_security,payable,paid_amount,remaining_amount,payment_method,status,visit_id,user_id,hotel_id,cb_status,ipAddress,systemUser,systemName,PaymentId,chargeid,receipturl,paymentstatus,paymessage)
OUTPUT INSERTED.id INTO @InsertedPaymentsLogIds(id)
VALUES(@reg,@arrival,@departure,@current,@name,@grand,@security,@payable,@paid,@remaining,@method,@status,@visit,@user,@hotel,'1',@ip,@systemUser,@systemName,@paymentId,@chargeId,@receipt,@paymentStatus,@paymessage);
SELECT TOP (1) id FROM @InsertedPaymentsLogIds;"
            : @"
DECLARE @InsertedPaymentsLogIds TABLE (id int NOT NULL);
INSERT INTO dbo.PaymentsLogTB
(reg_id,arrival_date,departure_date,currentdate,name,grand_total,room_security,payable,paid_amount,remaining_amount,payment_method,status,visit_id,user_id,hotel_id,cb_status,ipAddress,systemUser,systemName)
OUTPUT INSERTED.id INTO @InsertedPaymentsLogIds(id)
VALUES(@reg,@arrival,@departure,@current,@name,@grand,@security,@payable,@paid,@remaining,@method,@status,@visit,@user,@hotel,'1',@ip,@systemUser,@systemName);
SELECT TOP (1) id FROM @InsertedPaymentsLogIds;";

        await using var cmd = new SqlCommand(sql, cn, tx);
        cmd.Parameters.Add("@reg",SqlDbType.VarChar,50).Value=request.RegId;
        cmd.Parameters.Add("@arrival",SqlDbType.VarChar,50).Value=guest.Arrival;
        cmd.Parameters.Add("@departure",SqlDbType.VarChar,50).Value=guest.Departure;
        cmd.Parameters.Add("@current",SqlDbType.DateTime).Value=now;
        cmd.Parameters.Add("@name",SqlDbType.VarChar,250).Value=movementName ?? guest.Name;
        cmd.Parameters.Add("@grand",SqlDbType.VarChar,50).Value=totals.GrandTotal.ToString(CultureInfo.InvariantCulture);
        cmd.Parameters.Add("@security",SqlDbType.VarChar,50).Value=totals.RoomSecurity.ToString(CultureInfo.InvariantCulture);
        cmd.Parameters.Add("@payable",SqlDbType.VarChar,50).Value=payable.ToString(CultureInfo.InvariantCulture);
        cmd.Parameters.Add("@paid",SqlDbType.VarChar,50).Value=amount.ToString(CultureInfo.InvariantCulture);
        cmd.Parameters.Add("@remaining",SqlDbType.VarChar,50).Value=remaining.ToString(CultureInfo.InvariantCulture);
        cmd.Parameters.Add("@method",SqlDbType.VarChar,100).Value=request.Method??string.Empty;
        cmd.Parameters.Add("@status",SqlDbType.VarChar,50).Value=string.IsNullOrWhiteSpace(guest.Status)?"reservation":guest.Status;
        cmd.Parameters.Add("@visit",SqlDbType.VarChar,50).Value=visit??string.Empty;
        cmd.Parameters.Add("@user",SqlDbType.VarChar,50).Value=userId;
        cmd.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotelId;
        cmd.Parameters.Add("@ip",SqlDbType.VarChar,64).Value=ip;
        cmd.Parameters.Add("@systemUser",SqlDbType.VarChar,150).Value=userName;
        cmd.Parameters.Add("@systemName",SqlDbType.VarChar,150).Value=Environment.MachineName;

        if (hasExtendedPaymentColumns)
        {
            cmd.Parameters.Add("@paymentId",SqlDbType.VarChar,200).Value=request.PaymentId??string.Empty;
            cmd.Parameters.Add("@chargeId",SqlDbType.VarChar,200).Value=request.ChargeId??string.Empty;
            cmd.Parameters.Add("@receipt",SqlDbType.VarChar,1000).Value=request.ReceiptUrl??string.Empty;
            cmd.Parameters.Add("@paymentStatus",SqlDbType.VarChar,100).Value=request.PaymentStatus??string.Empty;
            cmd.Parameters.Add("@paymessage",SqlDbType.VarChar,-1).Value=request.PayMessage??string.Empty;
        }

        var inserted = await cmd.ExecuteScalarAsync(ct);
        return inserted == null || inserted == DBNull.Value
            ? 0
            : Convert.ToInt32(inserted, CultureInfo.InvariantCulture);
    }

    private async Task<CheckInTotals> UpdatePaymentTotalsAsync(
        SqlConnection cn, SqlTransaction? tx, string hotelId, string regId, CancellationToken ct,
        string? paymentMethod = null, bool? roundTotalOverride = null, decimal? paidAfterArchivePayment = null,
        bool requireUpdate = false, string? statusOverride = null)
    {
        var round = roundTotalOverride ?? await IsRoundTotalAsync(cn, tx, hotelId, ct);
        var totals = await LoadTotalsAsync(cn, tx, hotelId, regId, round, ct);
        if (paidAfterArchivePayment.HasValue)
        {
            totals.PaidAmount = paidAfterArchivePayment.Value;
            if(totals.CompanyTransferred<=0) totals.Remaining = Math.Round(totals.GrandTotal - totals.PaidAmount, 2);
        }
        var guest = await GetGuestSummaryAsync(cn, tx, hotelId, regId, ct);
        if (guest != null && !string.IsNullOrWhiteSpace(statusOverride)) guest.Status = statusOverride;
        var method=paymentMethod??totals.PaymentMethod??string.Empty;
        const string sql=@"
MERGE dbo.PaymentsUpdateTB AS target
USING (SELECT @reg reg_id,@hotel hotel_id) AS src ON target.reg_id=src.reg_id AND target.hotel_id=src.hotel_id
WHEN MATCHED THEN UPDATE SET arrival_date=@arrival,departure_date=@departure,currentdate=@now,name=@name,grand_total=@grand,room_security=@security,payable=@payable,paid_amount=@paid,remaining_amount=@remaining,payment_method=@method,status=@status,visit_id=@visit
WHEN NOT MATCHED THEN INSERT(reg_id,arrival_date,departure_date,currentdate,name,grand_total,room_security,payable,paid_amount,remaining_amount,payment_method,status,visit_id,user_id,hotel_id,systemUser,systemName,ipAddress)
VALUES(@reg,@arrival,@departure,@now,@name,@grand,@security,@payable,@paid,@remaining,@method,@status,@visit,'',@hotel,'MVC',@system,'');";
        await using var cmd=new SqlCommand(sql,cn,tx);cmd.Parameters.Add("@reg",SqlDbType.VarChar,50).Value=regId;cmd.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotelId;
        cmd.Parameters.Add("@arrival",SqlDbType.VarChar,50).Value=guest?.Arrival??string.Empty;cmd.Parameters.Add("@departure",SqlDbType.VarChar,50).Value=guest?.Departure??string.Empty;cmd.Parameters.Add("@now",SqlDbType.DateTime).Value=_hotelClock.GetHotelNow(hotelId);
        cmd.Parameters.Add("@name",SqlDbType.VarChar,250).Value=guest?.Name??string.Empty;cmd.Parameters.Add("@grand",SqlDbType.VarChar,50).Value=totals.GrandTotal.ToString(CultureInfo.InvariantCulture);cmd.Parameters.Add("@security",SqlDbType.VarChar,50).Value=totals.RoomSecurity.ToString(CultureInfo.InvariantCulture);
        cmd.Parameters.Add("@payable",SqlDbType.VarChar,50).Value=totals.Payable.ToString(CultureInfo.InvariantCulture);cmd.Parameters.Add("@paid",SqlDbType.VarChar,50).Value=totals.PaidAmount.ToString(CultureInfo.InvariantCulture);cmd.Parameters.Add("@remaining",SqlDbType.VarChar,50).Value=(totals.CompanyTransferred>0?0m:totals.Remaining).ToString(CultureInfo.InvariantCulture);
        cmd.Parameters.Add("@method",SqlDbType.VarChar,100).Value=method;cmd.Parameters.Add("@status",SqlDbType.VarChar,50).Value=guest?.Status??string.Empty;cmd.Parameters.Add("@visit",SqlDbType.VarChar,50).Value=guest?.VisitId??string.Empty;cmd.Parameters.Add("@system",SqlDbType.VarChar,150).Value=Environment.MachineName;
        try { await cmd.ExecuteNonQueryAsync(ct); }
        catch (SqlException ex)
        {
            _logger.LogDebug(ex, "PaymentsUpdateTB MERGE failed for {RegId}.", regId);
            // Cancelled/no-show collection must not commit a payment log unless the
            // corresponding outstanding balance has also been updated.
            if (requireUpdate) throw;
        }
        return totals;
    }

    private async Task InsertSystemLogAsync(SqlConnection cn,SqlTransaction? tx,string hotelId,string userId,string userName,string ip,string description,string regId,CancellationToken ct)
        => await InsertSystemLogAsync(cn,tx,hotelId,userName,ip,$"{description},{regId}",ct);

    private async Task InsertSystemLogAsync(SqlConnection cn,SqlTransaction? tx,string hotelId,string userName,string ip,string description,CancellationToken ct)
    {
        try
        {
            await using var cmd=new SqlCommand("INSERT INTO dbo.LogTB(hotel_id,description,date,ip,system,username) VALUES(@hotel,@description,@date,@ip,@system,@user)",cn,tx);
            cmd.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotelId;cmd.Parameters.Add("@description",SqlDbType.VarChar,-1).Value=description;cmd.Parameters.Add("@date",SqlDbType.VarChar,100).Value=_hotelClock.GetHotelNow(hotelId).ToString(CultureInfo.InvariantCulture);
            cmd.Parameters.Add("@ip",SqlDbType.VarChar,64).Value=ip??string.Empty;cmd.Parameters.Add("@system",SqlDbType.VarChar,150).Value=Environment.MachineName;cmd.Parameters.Add("@user",SqlDbType.VarChar,150).Value=userName??string.Empty;await cmd.ExecuteNonQueryAsync(ct);
        }
        catch(SqlException ex){_logger.LogDebug(ex,"Legacy LogTB insert failed.");}
    }

    private async Task InsertReservationActionLogAsync(SqlConnection cn,SqlTransaction? tx,string hotelId,string userId,string userName,string ip,string regId,string action,string detail,CancellationToken ct)
    {
        // Record reservation mutations in the existing dbo.Reserv_log table.
        // LogTB is retained for general system history. No new action-log table is required.
        await InsertSystemLogAsync(cn,tx,hotelId,userName,ip,$"({action}),{regId},{detail}",ct);

        // The Guest Log reads dbo.Reserv_log.
        // Use the SAME SQL transaction as the room/payment/guest mutation to prevent
        // an action from committing without a corresponding registration audit entry.
        var changes = await ReservationChangeAudit.ChangesSinceCaptureAsync(
            cn, tx, hotelId, regId, ct, action);
        await ReservationAuditWriter.WriteAsync(
            cn, tx, hotelId, regId, userId, userName, ip,
            action, $"{action} | {detail}{changes}", _hotelClock.GetHotelNow(hotelId), ct);
    }

    private async Task<PaymentLogInternal?> GetPaymentLogRowAsync(SqlConnection cn,SqlTransaction tx,string hotelId,string regId,int id,CancellationToken ct,bool forUpdate=false)
    {
        var sql="SELECT TOP 1 * FROM dbo.PaymentsLogTB " + (forUpdate ? "WITH (UPDLOCK,HOLDLOCK) " : "") +
                "WHERE hotel_id=@hotel AND reg_id=@reg AND id=@id";
        await using var cmd=new SqlCommand(sql,cn,tx);
        cmd.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotelId;cmd.Parameters.Add("@reg",SqlDbType.VarChar,50).Value=regId;cmd.Parameters.Add("@id",SqlDbType.Int).Value=id;
        await using var rd=await cmd.ExecuteReaderAsync(ct);if(!await rd.ReadAsync(ct))return null;
        return new PaymentLogInternal{Id=I(rd,"id"),Amount=M(rd,"paid_amount"),Method=S(rd,"payment_method"),Name=S(rd,"name"),Date=DateAny(rd,"currentdate"),PaymentId=S(rd,"PaymentId"),ChargeId=S(rd,"chargeid"),RefundId=S(rd,"RefundId"),ExternalRefundId=S(rd,"externalrefundid"),ReceiptUrl=S(rd,"receipturl"),PayMessage=S(rd,"paymessage")};
    }

    private async Task<decimal> GetRefundedAmountAsync(SqlConnection cn,SqlTransaction? tx,string hotelId,string regId,string paymentId,string chargeId,int originalId,CancellationToken ct)
    {
        await using var cmd=new SqlCommand(@"
IF EXISTS
(
    SELECT 1
    FROM dbo.PaymentsLogTB
    WHERE hotel_id=@hotel AND reg_id=@reg AND id<>@id
      AND ISNULL(TRY_CONVERT(decimal(18,2),paid_amount),0)<0
      AND LTRIM(RTRIM(ISNULL(externalrefundid,'')))=CONVERT(varchar(50),@id)
)
BEGIN
    SELECT ISNULL(SUM(ABS(ISNULL(TRY_CONVERT(decimal(18,2),paid_amount),0))),0)
    FROM dbo.PaymentsLogTB
    WHERE hotel_id=@hotel AND reg_id=@reg AND id<>@id
      AND ISNULL(TRY_CONVERT(decimal(18,2),paid_amount),0)<0
      AND LTRIM(RTRIM(ISNULL(externalrefundid,'')))=CONVERT(varchar(50),@id);
END
ELSE
BEGIN
    -- Compatibility with older WebForms refund rows that did not link back by
    -- PaymentLog ID. Only provider-backed rows can be matched safely by
    -- PaymentId/chargeid. A manual payment has neither identifier, therefore
    -- generic RefundId matching would incorrectly consume refunds belonging to
    -- other payment rows on the same reservation.
    SELECT ISNULL(SUM(ABS(ISNULL(TRY_CONVERT(decimal(18,2),paid_amount),0))),0)
    FROM dbo.PaymentsLogTB
    WHERE hotel_id=@hotel
      AND reg_id=@reg
      AND id<>@id
      AND ISNULL(TRY_CONVERT(decimal(18,2),paid_amount),0)<0
      AND
      (
          (@pi<>'' AND PaymentId=@pi)
          OR (@ch<>'' AND chargeid=@ch)
      );
END;",cn,tx);
        cmd.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotelId;cmd.Parameters.Add("@reg",SqlDbType.VarChar,50).Value=regId;cmd.Parameters.Add("@id",SqlDbType.Int).Value=originalId;cmd.Parameters.Add("@pi",SqlDbType.VarChar,200).Value=paymentId??string.Empty;cmd.Parameters.Add("@ch",SqlDbType.VarChar,200).Value=chargeId??string.Empty;
        return DbDecimal(await cmd.ExecuteScalarAsync(ct));
    }

    private async Task<TerminalPaymentResult> RefundStripeProviderAsync(
        SqlConnection cn, string hotelId, PaymentLogInternal original, decimal amount, CancellationToken ct)
    {
        try
        {
            var chargeId = (original.ChargeId ?? string.Empty).Trim();
            if (!chargeId.StartsWith("ch_", StringComparison.OrdinalIgnoreCase))
                return TerminalFail("A valid Stripe charge ID is required for the refund.");

            // Match WebForms exactly: tokenized auto-payments may live on the platform
            // account, while normal PDQ/Terminal payments live on the hotel's connected
            // account. Check the platform first, then retry the connected account only
            // when Stripe reports that the charge is missing.
            var platformSecret = await GetPlatformStripeSecretAsync(cn, ct);
            if (string.IsNullOrWhiteSpace(platformSecret))
                return TerminalFail("Stripe platform secret key is not configured.");

            var connected = await GetStripeSettingsAsync(cn, hotelId, ct);
            JsonDocument? chargeDoc = null;
            string refundSecret = platformSecret;
            string refundAccount = string.Empty;
            bool isPlatformCharge = false;

            async Task<(HttpStatusCode status, string raw)> SendStripeAsync(
                HttpMethod method, string url, string secret, string accountId,
                Dictionary<string, string>? form)
            {
                var client = _httpClientFactory.CreateClient();
                using var msg = new HttpRequestMessage(method, url);
                msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
                if (!string.IsNullOrWhiteSpace(accountId))
                    msg.Headers.TryAddWithoutValidation("Stripe-Account", accountId);
                if (form != null) msg.Content = new FormUrlEncodedContent(form);
                using var resp = await client.SendAsync(msg, ct);
                var raw = await resp.Content.ReadAsStringAsync(ct);
                return (resp.StatusCode, raw);
            }

            var platformGet = await SendStripeAsync(
                HttpMethod.Get,
                $"https://api.stripe.com/v1/charges/{Uri.EscapeDataString(chargeId)}",
                platformSecret, string.Empty, null);

            if ((int)platformGet.status >= 200 && (int)platformGet.status < 300)
            {
                chargeDoc = JsonDocument.Parse(platformGet.raw);
                isPlatformCharge = true;
            }
            else
            {
                var missing = (int)platformGet.status == 404 ||
                              platformGet.raw.Contains("resource_missing", StringComparison.OrdinalIgnoreCase);
                if (!missing)
                    return TerminalFail("Stripe refund failed. " + ExtractApiError(platformGet.raw, platformGet.status.ToString()));

                if (string.IsNullOrWhiteSpace(connected.Secret) || string.IsNullOrWhiteSpace(connected.AccountId))
                    return TerminalFail("Unable to create the connected Stripe account request.");

                var connectedGet = await SendStripeAsync(
                    HttpMethod.Get,
                    $"https://api.stripe.com/v1/charges/{Uri.EscapeDataString(chargeId)}",
                    connected.Secret, connected.AccountId, null);

                if ((int)connectedGet.status < 200 || (int)connectedGet.status >= 300)
                    return TerminalFail("Stripe refund failed. " + ExtractApiError(connectedGet.raw, connectedGet.status.ToString()));

                chargeDoc = JsonDocument.Parse(connectedGet.raw);
                refundSecret = connected.Secret;
                refundAccount = connected.AccountId;
            }

            using (chargeDoc)
            {
                var charge = chargeDoc.RootElement;
                var paid = charge.TryGetProperty("paid", out var paidEl) && paidEl.ValueKind == JsonValueKind.True;
                var captured = charge.TryGetProperty("captured", out var capturedEl) && capturedEl.ValueKind == JsonValueKind.True;
                var refunded = charge.TryGetProperty("refunded", out var refundedEl) && refundedEl.ValueKind == JsonValueKind.True;
                if (!paid) return TerminalFail("This Stripe charge was not successfully paid.");
                if (!captured) return TerminalFail("This Stripe charge has not been captured.");

                var currency = JsonString(charge, "currency");
                if (string.IsNullOrWhiteSpace(currency)) currency = "gbp";
                var factor = IsZeroDecimalCurrency(currency) ? 1m : 100m;
                var refundMinor = checked((long)Math.Round(Math.Abs(amount) * factor, MidpointRounding.AwayFromZero));
                var chargeMinor = JsonLong(charge, "amount");
                var refundedMinor = JsonLong(charge, "amount_refunded");
                var remainingMinor = chargeMinor - refundedMinor;

                if (remainingMinor <= 0 || refunded)
                    return TerminalFail("This Stripe charge is already fully refunded.");
                if (refundMinor > remainingMinor)
                    return TerminalFail(
                        "Refund amount exceeds the remaining Stripe amount. Remaining refundable amount is " +
                        (remainingMinor / factor).ToString("0.00", CultureInfo.InvariantCulture) + " " +
                        currency.ToUpperInvariant() + ".");

                var form = new Dictionary<string, string>
                {
                    ["charge"] = chargeId,
                    ["amount"] = refundMinor.ToString(CultureInfo.InvariantCulture)
                };

                // Same destination-charge handling as WebForms.
                if (isPlatformCharge)
                {
                    var transferId = JsonString(charge, "transfer");
                    if (!string.IsNullOrWhiteSpace(transferId))
                        form["reverse_transfer"] = "true";
                }

                var refundPost = await SendStripeAsync(
                    HttpMethod.Post, "https://api.stripe.com/v1/refunds",
                    refundSecret, refundAccount, form);

                if ((int)refundPost.status < 200 || (int)refundPost.status >= 300)
                    return TerminalFail("Stripe refund failed. " + ExtractApiError(refundPost.raw, refundPost.status.ToString()));

                using var refundDoc = JsonDocument.Parse(refundPost.raw);
                var id = JsonString(refundDoc.RootElement, "id");
                var status = JsonString(refundDoc.RootElement, "status");
                return new TerminalPaymentResult
                {
                    Success = !string.IsNullOrWhiteSpace(id),
                    Message = !string.IsNullOrWhiteSpace(id) ? "Stripe refund created." : "Stripe refund did not return an ID.",
                    PaymentIntentId = id,
                    Status = status,
                    Amount = amount
                };
            }
        }
        catch (Exception ex)
        {
            return TerminalFail("Stripe refund failed. " + ex.Message);
        }
    }

    private async Task<string> GetPlatformStripeSecretAsync(SqlConnection cn, CancellationToken ct)
    {
        try
        {
            await using var cmd = new SqlCommand(@"
SELECT TOP 1 ISNULL(mainaccountSecretkey,'')
FROM dbo.StripeSettingTB
ORDER BY ID DESC;", cn);
            return Convert.ToString(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture)?.Trim() ?? string.Empty;
        }
        catch (SqlException ex)
        {
            _logger.LogDebug(ex, "Stripe platform secret is unavailable.");
            return string.Empty;
        }
    }

    private async Task<TerminalPaymentResult> RefundCloverProviderAsync(SqlConnection cn,string hotelId,PaymentLogInternal original,decimal amount,CancellationToken ct)
    {
        try
        {
            var cfg=await GetCloverSettingsAsync(cn,hotelId,ct);if(cfg.AccessToken.Length==0||cfg.DeviceId.Length==0)return TerminalFail("Clover is not configured.");
            var paymentId=original.PaymentId.Length>0?original.PaymentId:original.ChargeId;if(paymentId.Length==0)return TerminalFail("Clover payment ID is missing.");
            var payload=JsonSerializer.Serialize(new{amount=(long)Math.Round(amount*100m,MidpointRounding.AwayFromZero)});var client=_httpClientFactory.CreateClient();
            using var msg=new HttpRequestMessage(HttpMethod.Post,$"https://apisandbox.dev.clover.com/connect/v1/payments/{Uri.EscapeDataString(paymentId)}/refunds");msg.Headers.Authorization=new AuthenticationHeaderValue("Bearer",cfg.AccessToken);msg.Headers.TryAddWithoutValidation("X-Clover-Device-Id",cfg.DeviceId);msg.Headers.TryAddWithoutValidation("X-POS-Id","TEST-API");msg.Content=new StringContent(payload,Encoding.UTF8,"application/json");
            using var response=await client.SendAsync(msg,ct);var raw=await response.Content.ReadAsStringAsync(ct);if(!response.IsSuccessStatusCode)return TerminalFail("Clover refund failed: "+ExtractApiError(raw,response.ReasonPhrase));
            string id=string.Empty;try{using var doc=JsonDocument.Parse(raw);var refund=JsonObject(doc.RootElement,"refund")??doc.RootElement;id=JsonString(refund,"id");}catch{}
            return new TerminalPaymentResult{Success=true,Message="Clover refund completed.",PaymentIntentId=id,Status="refunded",Amount=amount};
        }
        catch(Exception ex){return TerminalFail("Clover refund failed. "+ex.Message);}
    }

    private async Task<bool> IsRoundTotalAsync(SqlConnection cn,string hotelId,CancellationToken ct)=>await IsRoundTotalAsync(cn,null,hotelId,ct);
    private async Task<bool> IsRoundTotalAsync(SqlConnection cn,SqlTransaction? tx,string hotelId,CancellationToken ct)
    {
        foreach(var sql in new[]{"SELECT TOP 1 ISNULL(isRoundTotal,0) FROM dbo.HotelsSignUpTB WHERE hotel_id=@hotel","SELECT TOP 1 ISNULL(roundtotal,0) FROM dbo.HotelsSignUpTB WHERE hotel_id=@hotel"})
        {
            try{await using var cmd=new SqlCommand(sql,cn,tx);cmd.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotelId;var v=await cmd.ExecuteScalarAsync(ct);if(v!=null&&v!=DBNull.Value)return ToBool(v);}catch{}
        }
        return false;
    }

    private async Task<bool> ScalarBoolAsync(SqlConnection cn,string sql,string hotelId,CancellationToken ct)
    {
        try{await using var cmd=new SqlCommand(sql,cn);cmd.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotelId;return ToBool(await cmd.ExecuteScalarAsync(ct));}catch{return false;}
    }
    private async Task<int> ScalarIntAsync(SqlConnection cn,SqlTransaction? tx,string sql,string hotelId,string regId,CancellationToken ct)
    {
        await using var cmd=new SqlCommand(sql,cn,tx);cmd.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotelId;cmd.Parameters.Add("@reg",SqlDbType.VarChar,50).Value=regId;return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)??0,CultureInfo.InvariantCulture);
    }
    private async Task<string> ScalarStringAsync(SqlConnection cn,string sql,string hotelId,string regId,CancellationToken ct)
    {
        await using var cmd=new SqlCommand(sql,cn);cmd.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotelId;cmd.Parameters.Add("@reg",SqlDbType.VarChar,50).Value=regId;return Convert.ToString(await cmd.ExecuteScalarAsync(ct))?.Trim()??string.Empty;
    }

    private Task<TaxSettings> LoadTaxSettingsAsync(SqlConnection cn, string hotelId, CancellationToken ct)
        => LoadTaxSettingsAsync(cn, hotelId, ct, null);

    private async Task<TaxSettings> LoadTaxSettingsAsync(SqlConnection cn, string hotelId, CancellationToken ct, SqlTransaction? tx)
    {
        var s=new TaxSettings();
        try
        {
            await using var cmd=new SqlCommand("SELECT TOP 1 * FROM dbo.taxes WHERE hotel_id=@hotel",cn,tx);cmd.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotelId;await using var rd=await cmd.ExecuteReaderAsync(ct);
            if(await rd.ReadAsync(ct))
            {
                var vat=M(rd,"vat");var gst=M(rd,"gst");s.Label=vat>0?"VAT":"GST";s.GstPercent=vat>0?vat:gst;s.BedTaxPercent=M(rd,"bedtax");s.BankTransferTaxPercent=M(rd,"banktransfertax");s.IncludeInRate=B(rd,"isincludeinrate");
            }
        }
        catch(SqlException ex){_logger.LogDebug(ex,"Tax settings could not be loaded.");}
        return s;
    }

    private static bool CanDeleteByStatus(PermissionState p,string status)
    {
        if(!p.HasAction("DeleteRoom"))return false;
        if(IsCheckedOut(status))return p.HasAction("DeleteAfterCheckOut");
        if(IsCheckIn(status))return p.HasAction("DeleteAfterCheckIn");
        return true;
    }
    private static string DeleteLockTitle(PermissionState p,string status)
    {
        if(!p.HasAction("DeleteRoom"))return "Delete Room permission is required.";
        if(IsCheckedOut(status)&&!p.HasAction("DeleteAfterCheckOut"))return "Delete After Check-Out permission is required.";
        if(IsCheckIn(status)&&!p.HasAction("DeleteAfterCheckIn"))return "Delete After Check-In permission is required.";
        return string.Empty;
    }

    private void QueueAvailability(string hotelId,string hotelName,string userId,string userName,string ip,DateTime start,DateTime end,string categoryId)
    {
        if(string.IsNullOrWhiteSpace(hotelId))return;
        if(end.Date<start.Date)(start,end)=(end,start);
        try{_availabilityQueue.Queue(new AvailabilityAutoUpdateJob(hotelId,hotelName??string.Empty,userId??string.Empty,userName??string.Empty,ip??string.Empty,start.Date,end.Date,string.IsNullOrWhiteSpace(categoryId)?"0":categoryId));}
        catch(Exception ex){_logger.LogDebug(ex,"Availability background update could not be queued.");}
    }

    private static string BuildInvoiceUrl(string regId,string visitId,string hotelId,string userId,string userName,string method,string status,decimal security,decimal refund)
    {
        static string B64(string x)=>Convert.ToBase64String(Encoding.UTF8.GetBytes(x??string.Empty));
        return "/InvoiceRecieving.aspx?reg_id="+Uri.EscapeDataString(B64(regId))+"&vi="+Uri.EscapeDataString(B64(visitId))+"&hd="+Uri.EscapeDataString(B64(hotelId))+"&UD="+Uri.EscapeDataString(B64(userId))+"&UN="+Uri.EscapeDataString(B64(userName))+"&pm="+Uri.EscapeDataString(B64(method))+"&st="+Uri.EscapeDataString(B64(status))+"&security="+Uri.EscapeDataString(B64(security.ToString(CultureInfo.InvariantCulture)))+"&refund="+Uri.EscapeDataString(B64(refund.ToString(CultureInfo.InvariantCulture)));
    }

    private static string BuildCheckoutInvoiceUrl(string regId, string visitId, string hotelId, string userId, string userName,
        string paymentMethod, decimal roomSecurity, decimal paidAmount, decimal payable, string fbrInvoiceNo)
    {
        static string B64(string x) => Convert.ToBase64String(Encoding.UTF8.GetBytes(x ?? string.Empty));
        return "/BookingConfirmationInvoice.aspx?reg_id=" + Uri.EscapeDataString(B64(regId))
            + "&roomAmount=" + Uri.EscapeDataString(B64(roomSecurity.ToString(CultureInfo.InvariantCulture)))
            + "&visit=" + Uri.EscapeDataString(B64(visitId))
            + "&paidAmount=" + Uri.EscapeDataString(B64(paidAmount.ToString(CultureInfo.InvariantCulture)))
            + "&payable=" + Uri.EscapeDataString(B64(payable.ToString(CultureInfo.InvariantCulture)))
            + "&paymethod=" + Uri.EscapeDataString(B64(paymentMethod))
            + "&hd=" + Uri.EscapeDataString(B64(hotelId))
            + "&UN=" + Uri.EscapeDataString(B64(userName))
            + "&UD=" + Uri.EscapeDataString(B64(userId))
            + "&PG=" + Uri.EscapeDataString(B64("CHECK-OUT"))
            + "&FBR=" + Uri.EscapeDataString(B64(fbrInvoiceNo));
    }

    private async Task<StripeSettings> GetStripeSettingsAsync(SqlConnection cn,string hotelId,CancellationToken ct)
    {
        var s=new StripeSettings();
        try
        {
            await using var cmd=new SqlCommand("SELECT TOP 1 AccessToken,StripeUserId FROM dbo.HotelStripeAccounts WHERE HotelId=@hotel ORDER BY CreatedAt DESC",cn);cmd.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotelId;
            await using var rd=await cmd.ExecuteReaderAsync(ct);if(await rd.ReadAsync(ct)){s.Secret=S(rd,"AccessToken");s.AccountId=S(rd,"StripeUserId");}
        }
        catch(SqlException ex){_logger.LogDebug(ex,"Stripe settings unavailable.");}
        return s;
    }

    private async Task<JsonDocument> StripeRequestAsync(StripeSettings stripe,HttpMethod method,string url,Dictionary<string,string>? form,CancellationToken ct)
    {
        if(string.IsNullOrWhiteSpace(stripe.Secret))throw new InvalidOperationException("Stripe secret/access token is missing.");
        var client=_httpClientFactory.CreateClient();using var msg=new HttpRequestMessage(method,url);msg.Headers.Authorization=new AuthenticationHeaderValue("Bearer",stripe.Secret);
        if(!string.IsNullOrWhiteSpace(stripe.AccountId))msg.Headers.TryAddWithoutValidation("Stripe-Account",stripe.AccountId);
        if(form!=null)msg.Content=new FormUrlEncodedContent(form);
        using var resp=await client.SendAsync(msg,ct);var raw=await resp.Content.ReadAsStringAsync(ct);
        if(!resp.IsSuccessStatusCode)throw new InvalidOperationException(ExtractApiError(raw,resp.ReasonPhrase));
        return JsonDocument.Parse(string.IsNullOrWhiteSpace(raw)?"{}":raw);
    }

    private async Task<CloverSettings> GetCloverSettingsAsync(SqlConnection cn,string hotelId,CancellationToken ct)
    {
        var s=new CloverSettings();
        try
        {
            await using var cmd=new SqlCommand("SELECT TOP 1 access_token,merchant_id,device_serialno FROM dbo.clovertb WHERE hotel_id=@hotel",cn);cmd.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotelId;
            await using var rd=await cmd.ExecuteReaderAsync(ct);if(await rd.ReadAsync(ct)){s.AccessToken=S(rd,"access_token");s.MerchantId=S(rd,"merchant_id");s.DeviceId=S(rd,"device_serialno");}
        }
        catch(SqlException ex){_logger.LogDebug(ex,"Clover settings unavailable.");}
        return s;
    }

    private async Task<string> GetExistingFbrInvoiceNoAsync(SqlConnection cn,string hotelId,string regId,CancellationToken ct)
    {
        try
        {
            await using var cmd=new SqlCommand(@"
SELECT TOP 1 fbr_invoice_no FROM
(
 SELECT fbr_invoice_no,fbr_posted_at FROM dbo.GuestInformationLogTB WHERE hotel_id=@hotel AND reg_id=@reg AND ISNULL(fbr_invoice_no,'')<>''
 UNION ALL
 SELECT fbr_invoice_no,fbr_posted_at FROM dbo.NewReservationsTB WHERE hotel_id=@hotel AND reg_id=@reg AND ISNULL(fbr_invoice_no,'')<>''
)x ORDER BY CASE
 WHEN LOWER(REPLACE(REPLACE(LTRIM(RTRIM(ISNULL(fbr_invoice_no,''))),' ',''),'-',''))
      IN ('notfound','notavailable','na','n/a','null')
      OR fbr_invoice_no LIKE '%*Test*%' THEN 1 ELSE 0 END, fbr_posted_at DESC;",cn);cmd.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotelId;cmd.Parameters.Add("@reg",SqlDbType.VarChar,50).Value=regId;
            return Convert.ToString(await cmd.ExecuteScalarAsync(ct))?.Trim()??string.Empty;
        }
        catch{return string.Empty;}
    }

    private async Task<FbrSetting> GetFbrSettingAsync(SqlConnection cn, string hotelId,
        string paymentMethod, string? selectedAuthority, CancellationToken ct)
    {
        var route = await FiscalIntegrationService.ResolveCheckoutRouteAsync(cn, hotelId, selectedAuthority, ct);
        if (route == null) return new FbrSetting();
        var tax = await LoadTaxSettingsAsync(cn, hotelId, ct);
        return new FbrSetting
        {
            Enabled = route.Enabled, PosId = route.PosId, ApiUrl = route.InvoiceUrl,
            ItemCode = route.DefaultItemCode, PctCode = route.DefaultPctCode,
            TaxRate = IsCashMethod(paymentMethod) ? tax.GstPercent : tax.BankTransferTaxPercent
        };
    }

    private async Task SaveFbrResultAsync(SqlConnection cn,string hotelId,string regId,string invoiceNo,string status,string response,CancellationToken ct)
    {
        try
        {
            await using var cmd=new SqlCommand(@"
UPDATE dbo.GuestInformationLogTB SET fbr_invoice_no=@invoice,fbr_posted_at=GETDATE(),fbr_post_status=@status,fbr_response=@response WHERE hotel_id=@hotel AND reg_id=@reg;
UPDATE dbo.NewReservationsTB SET fbr_invoice_no=@invoice,fbr_posted_at=GETDATE(),fbr_post_status=@status,fbr_response=@response WHERE hotel_id=@hotel AND reg_id=@reg;",cn);
            cmd.Parameters.Add("@invoice",SqlDbType.NVarChar,100).Value=string.IsNullOrWhiteSpace(invoiceNo)?"Not Found":invoiceNo;cmd.Parameters.Add("@status",SqlDbType.NVarChar,50).Value=status??string.Empty;cmd.Parameters.Add("@response",SqlDbType.NVarChar,-1).Value=response??string.Empty;
            cmd.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotelId;cmd.Parameters.Add("@reg",SqlDbType.VarChar,50).Value=regId;await cmd.ExecuteNonQueryAsync(ct);
        }
        catch(SqlException ex){_logger.LogDebug(ex,"FBR result columns are unavailable.");}
    }

    private static bool IsValidFbrInvoice(string? invoice)
    {
        var s=(invoice??string.Empty).Trim();if(s.Length==0)return false;var n=s.Replace(" ","").Replace("-","").ToLowerInvariant();
        if(n is "notfound" or "notavailable" or "na" or "n/a" or "null")return false;return s.IndexOf("*Test*",StringComparison.OrdinalIgnoreCase)<0;
    }

    private static TerminalPaymentResult TerminalFail(string message)=>new(){Success=false,Message=message};
    private static string ExtractApiError(string raw,string? fallback)
    {
        if(!string.IsNullOrWhiteSpace(raw))
        {
            try{using var doc=JsonDocument.Parse(raw);var root=doc.RootElement;var err=JsonObject(root,"error");if(err.HasValue){var m=FirstJsonString(err.Value,"message","code","decline_code");if(m.Length>0)return m;}var m2=FirstJsonString(root,"message","errorMessage","detail");if(m2.Length>0)return m2;}catch{}
            return raw.Length>500?raw[..500]:raw;
        }
        return fallback??"External payment service returned an error.";
    }
    private static JsonElement? JsonObject(JsonElement root,string name)=>root.ValueKind==JsonValueKind.Object&&root.TryGetProperty(name,out var v)&&v.ValueKind==JsonValueKind.Object?v:null;
    private static string JsonString(JsonElement root,string name)
    {
        if(root.ValueKind!=JsonValueKind.Object||!root.TryGetProperty(name,out var v))return string.Empty;
        return v.ValueKind==JsonValueKind.String?v.GetString()??string.Empty:v.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False?v.ToString():string.Empty;
    }
    private static long JsonLong(JsonElement root,string name)=>root.ValueKind==JsonValueKind.Object&&root.TryGetProperty(name,out var v)&&v.TryGetInt64(out var n)?n:0;
    private static string FirstJsonString(JsonElement root,params string[] names){foreach(var n in names){var v=JsonString(root,n);if(v.Length>0)return v;}return string.Empty;}

    private static int CalculateMonthCount(DateTime arrival,DateTime departure)
    {
        if(departure.Date<=arrival.Date)return 0;var months=(departure.Year-arrival.Year)*12+departure.Month-arrival.Month;if(departure.Day>arrival.Day)months++;return Math.Max(1,months);
    }
    // An Individual booking can still have two or more rooms with different
    // arrival/departure dates. In that case master dates must be room-led, just
    // as they are for Group bookings. Segments of ONE room do not count as
    // multiple rooms.
    private static bool HasMixedDatesAcrossRooms(IEnumerable<CheckInChargeRow> charges)
    {
        var rooms = charges
            .Where(x => string.Equals(x.Description?.Trim(), "Room Rent", StringComparison.OrdinalIgnoreCase))
            .Where(x => !string.IsNullOrWhiteSpace(x.RoomNo) &&
                        !string.Equals(x.RoomNo.Trim(), "UNASSIGNED", StringComparison.OrdinalIgnoreCase))
            .Where(x => x.ArrivalDate.HasValue && x.DepartureDate.HasValue)
            .ToList();
        if (rooms.Select(x => x.RoomNo.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() < 2)
            return false;
        return rooms.Select(x => (x.ArrivalDate!.Value.Date, x.DepartureDate!.Value.Date))
                    .Distinct().Skip(1).Any();
    }

    private static void ApplyReservationDateModeFromCharges(CheckInPageViewModel model)
    {
        model.HasMixedRoomDates = HasMixedDatesAcrossRooms(model.Charges ?? new List<CheckInChargeRow>());
        if (IsSingleReservationType(model.ReservationType))
        {
            model.ReservationDateMode = "single";
            return;
        }

        // Group reservations can be created either with one common stay range for
        // every room or with room-level dates.  The legacy data does not persist a
        // dedicated date-mode flag, so derive it from Room Rent rows instead of
        // assuming every Group booking uses different dates.
        var roomRows = (model.Charges ?? new List<CheckInChargeRow>())
            .Where(x => x.Description.Equals("Room Rent", StringComparison.OrdinalIgnoreCase))
            .Where(x => x.ArrivalDate.HasValue && x.DepartureDate.HasValue)
            .ToList();

        if (roomRows.Count <= 1)
        {
            model.ReservationDateMode = "groupSame";
            return;
        }

        var firstArrival = roomRows[0].ArrivalDate!.Value.Date;
        var firstDeparture = roomRows[0].DepartureDate!.Value.Date;
        var allSame = roomRows.All(x =>
            x.ArrivalDate!.Value.Date == firstArrival &&
            x.DepartureDate!.Value.Date == firstDeparture);

        model.ReservationDateMode = allSame ? "groupSame" : "groupDifferent";
    }

    private static bool IsSingleReservationType(string? type)
    {
        var s=(type??string.Empty).Trim();return s.Length==0||s.Equals("Individual",StringComparison.OrdinalIgnoreCase)||s.Equals("Single",StringComparison.OrdinalIgnoreCase);
    }
    private static bool IsReservation(string? status)=>NormalizeStatus(status)=="reservation";
    private static bool IsCheckIn(string? status){var s=NormalizeStatus(status);return s is "checkin" or "checkedin";}
    private static bool IsCheckedOut(string? status){var s=NormalizeStatus(status);return s is "checkout" or "checkedout";}
    private static string NormalizeStatus(string? s)=>new((s??string.Empty).Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
    private static bool IsZeroDecimalCurrency(string? currency)
    {
        var c=(currency??string.Empty).Trim().ToUpperInvariant();
        return c is "BIF" or "CLP" or "DJF" or "GNF" or "JPY" or "KMF" or "KRW" or "MGA" or "PYG" or "RWF" or "UGX" or "VND" or "VUV" or "XAF" or "XOF" or "XPF";
    }

    private static bool IsCashMethod(string? method)=>(method??string.Empty).Trim().Equals("cash",StringComparison.OrdinalIgnoreCase);
    private static bool IsCardMethod(string? method)
    {
        var s=(method??string.Empty);return s.Contains("card",StringComparison.OrdinalIgnoreCase)||s.Contains("stripe",StringComparison.OrdinalIgnoreCase)||s.Contains("clover",StringComparison.OrdinalIgnoreCase)||s.Contains("pdq",StringComparison.OrdinalIgnoreCase);
    }
    private static string FmtLegacyDate(DateTime date)=>date.ToString("MM-dd-yyyy",CultureInfo.InvariantCulture);
    private static string NormalizeTime(string? value,string fallback)=>string.IsNullOrWhiteSpace(value)?fallback:value.Trim();
    private static string NormalizeCurrencyCode(string? symbol)
    {
        var s=(symbol??string.Empty).Trim().ToUpperInvariant();return s switch{"£" or "GBP"=>"GBP","$" or "USD"=>"USD","€" or "EUR"=>"EUR","AED"=>"AED","PKR" or "RS" or "RS." or "₨"=>"PKR","₹" or "INR"=>"INR","¥" or "JPY"=>"JPY","CNY" or "RMB"=>"CNY","SAR"=>"SAR","QAR"=>"QAR","KWD"=>"KWD","BHD"=>"BHD","OMR"=>"OMR","CAD"=>"CAD","AUD"=>"AUD","NZD"=>"NZD","CHF"=>"CHF","TRY" or "₺"=>"TRY",_=>s.Length==3?s:"GBP"};
    }
    private static string NormalizeCurrencySymbol(string? raw,string? normalizedCode=null)
    {
        var original=(raw??string.Empty).Trim();
        if(original.Length>0 && original.Length<=4 && original.Any(ch=>!char.IsLetter(ch) && !char.IsWhiteSpace(ch))) return original;
        var code=(normalizedCode??NormalizeCurrencyCode(original)).Trim().ToUpperInvariant();
        return code switch
        {
            "GBP"=>"£","USD"=>"$","EUR"=>"€","PKR"=>"₨","INR"=>"₹","JPY"=>"¥","CNY"=>"¥",
            "AED"=>"د.إ","SAR"=>"﷼","QAR"=>"﷼","KWD"=>"د.ك","BHD"=>"د.ب","OMR"=>"ر.ع.",
            "CAD"=>"C$","AUD"=>"A$","NZD"=>"NZ$","CHF"=>"CHF","TRY"=>"₺",
            _=>original.Length>0?original:code
        };
    }
    private static object Db(string? value)=>string.IsNullOrWhiteSpace(value)?DBNull.Value:value.Trim();
    private static decimal DbDecimal(object? value)
    {
        if(value==null||value==DBNull.Value)return 0m;var s=Convert.ToString(value,CultureInfo.InvariantCulture)?.Replace(",","").Trim()??"0";return decimal.TryParse(s,NumberStyles.Any,CultureInfo.InvariantCulture,out var d)?d:decimal.TryParse(s,out d)?d:0m;
    }
    private static bool ToBool(object? value)
    {
        if(value==null||value==DBNull.Value)return false;var s=Convert.ToString(value,CultureInfo.InvariantCulture)?.Trim()??string.Empty;return s=="1"||s.Equals("true",StringComparison.OrdinalIgnoreCase)||s.Equals("yes",StringComparison.OrdinalIgnoreCase)||s.Equals("yesok",StringComparison.OrdinalIgnoreCase);
    }
    private static string S(SqlDataReader rd,string name){try{var i=rd.GetOrdinal(name);return rd.IsDBNull(i)?string.Empty:Convert.ToString(rd.GetValue(i),CultureInfo.InvariantCulture)?.Trim()??string.Empty;}catch{return string.Empty;}}
    private static int I(SqlDataReader rd,string name){try{var s=S(rd,name);return int.TryParse(s,NumberStyles.Any,CultureInfo.InvariantCulture,out var i)?i:0;}catch{return 0;}}
    private static decimal M(SqlDataReader rd,string name){try{var i=rd.GetOrdinal(name);return rd.IsDBNull(i)?0m:DbDecimal(rd.GetValue(i));}catch{return 0m;}}
    private static bool B(SqlDataReader rd,string name){try{var i=rd.GetOrdinal(name);return !rd.IsDBNull(i)&&ToBool(rd.GetValue(i));}catch{return false;}}
    private static DateTime? DateAny(SqlDataReader rd,string name){try{var i=rd.GetOrdinal(name);return rd.IsDBNull(i)?null:DateAny(rd.GetValue(i));}catch{return null;}}
    private static DateTime? DateAny(object? value)
    {
        if(value==null||value==DBNull.Value)return null;if(value is DateTime dt)return dt;var s=Convert.ToString(value,CultureInfo.InvariantCulture)?.Trim();if(string.IsNullOrWhiteSpace(s))return null;
        string[] formats={"MM-dd-yyyy","MM/dd/yyyy","dd/MM/yyyy","yyyy-MM-dd","M/d/yyyy","d/M/yyyy","MMM d yyyy h:mmtt","MMM dd yyyy hh:mmtt"};
        if(DateTime.TryParseExact(s,formats,CultureInfo.InvariantCulture,DateTimeStyles.AllowWhiteSpaces,out dt))return dt;if(DateTime.TryParse(s,CultureInfo.InvariantCulture,DateTimeStyles.AllowWhiteSpaces,out dt))return dt;if(DateTime.TryParse(s,out dt))return dt;return null;
    }
}
