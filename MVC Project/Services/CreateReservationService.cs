using System.Data;
using System.Globalization;
using System.Net;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Orapmshms.Models;
using Orapmshms.Services.AvailabilityJobs;

namespace Orapmshms.Services;

/// <summary>
/// ASP.NET Core MVC conversion of ExtendedReservation.aspx creation flow.
/// The UI is intentionally separate from the business logic; every amount and room
/// assignment is revalidated server-side before the transaction is committed.
/// </summary>
public sealed class CreateReservationService :  ICreateReservationService
{
    private readonly string _connectionString;
    private readonly IHotelClock _hotelClock;
    private readonly IAvailabilityAutoUpdateQueue _availabilityQueue;
    private readonly ICheckInService _checkIn;
    private readonly ILogger<CreateReservationService> _logger;

    public CreateReservationService(
        IConfiguration configuration,
        IHotelClock hotelClock,
        IHttpClientFactory httpClientFactory,
        IAvailabilityAutoUpdateQueue availabilityQueue,
        ILoggerFactory loggerFactory)
    {
        _connectionString = configuration.GetConnectionString("con")
            ?? throw new InvalidOperationException("ConnectionStrings:con is missing.");
        _hotelClock = hotelClock;
        _availabilityQueue = availabilityQueue;
        _logger = loggerFactory.CreateLogger<CreateReservationService>();
        _checkIn = new CheckInService(
            configuration,
            hotelClock,
            httpClientFactory,
            availabilityQueue,
            loggerFactory.CreateLogger<CheckInService>());
    }

    public async Task<CreateReservationPageViewModel> GetPageAsync(
        string hotelId,
        string hotelName,
        string userId,
        string userName,
        string role,
        string hotelRole,
        CancellationToken ct = default)
    {
        EnsureSession(hotelId, userId);

        // Reuse the already-converted PMS lookup/settings implementation where it is
        // identical to the new-reservation requirements.
        var common = await _checkIn.GetPageAsync(hotelId, hotelName, userId, userName, null, ct);

        var model = new CreateReservationPageViewModel
        {
            HotelId = hotelId,
            HotelName = hotelName,
            UserId = userId,
            UserName = userName,
            Role = role,
            HotelRole = hotelRole,
            HotelToday = _hotelClock.GetHotelToday(hotelId),
            Currency = common.Currency,
            CurrencyCode = common.CurrencyCode,
            IsMonthWise = common.IsMonthWise,
            IsCouncil = role.Equals("Council", StringComparison.OrdinalIgnoreCase),
            TaxLabel = common.TaxLabel,
            GstPercent = common.GstPercent,
            BedTaxPercent = common.BedTaxPercent,
            TaxSelectionEnabled = common.TaxIncludedInRate,
            Countries = common.Countries,
            Sources = common.Sources,
            Companies = common.Companies
        };

        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);

        // Use the exact WebForms room-category source (create_room/localcategoryid) rather than
        // a broader shared lookup, so downstream rate/occupancy queries receive the same key.
        model.Categories = (await LoadRoomCategoriesAsync(cn, hotelId, ct)).ToList();
        if (model.IsCouncil)
        {
            var allowed = await CouncilRoomAccess.LoadAsync(cn, null, hotelId, userId, ct, categories: true);
            model.Categories = model.Categories.Where(x => allowed.Contains(x.Text)).ToList();
        }

        // Re-read the Reservation.aspx tax/permission settings directly so the MVC page follows
        // the legacy Reservation page exactly (VAT vs GST, Bed Tax visibility, and action permissions).
        var settings = await LoadReservationSettingsAsync(cn, hotelId, userId, ct);
        model.IsMonthWise = settings.IsMonthWise;
        model.TaxLabel = settings.TaxLabel;
        model.GstPercent = settings.GstPercent;
        model.BedTaxPercent = settings.BedTaxPercent;
        model.TaxSelectionEnabled = settings.TaxSelectionEnabled;
        model.HasPrimaryTaxConfigured = settings.HasPrimaryTaxConfigured;
        model.HasBedTaxConfigured = settings.HasBedTaxConfigured;
        model.HasDiscountPermission = settings.HasDiscount;
        model.HasGstPermission = settings.HasGst;
        model.HasBedTaxPermission = settings.HasBedTax;
        model.HasProvisionalPermission = settings.HasProvisional;
        model.HasRoomShufflePermission = settings.HasRoomShuffle;
        model.HasReservationTypePermission = settings.HasReservationType;

        // Room-level tax selection is intentionally independent from the legacy
        // isincludeinrate switch. If a tax is configured and the user has permission,
        // the Create Reservation page shows a checkbox so the user can decide whether
        // that tax is added to this room.

        return model;
    }

    public Task<IReadOnlyList<LookupOption>> GetCitiesAsync(string country, CancellationToken ct = default)
        => _checkIn.GetCitiesAsync(country, ct);

    public async Task<IReadOnlyList<LookupOption>> GetRatePlansAsync(
        string hotelId,
        string categoryId,
        string userId,
        string role,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(categoryId) || categoryId.Trim() == "*")
            return Array.Empty<LookupOption>();
        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        var categoryName = await ResolveCategoryNameAsync(cn, null, hotelId, categoryId, ct);
        if (string.IsNullOrWhiteSpace(categoryName)) return Array.Empty<LookupOption>();

        return await LoadCategoryRatePlansAsync(cn, hotelId, categoryId, categoryName, userId, role, ct);
    }

    // Use the same hotel-scoped plan source and case-insensitive, trimmed key
    // matching as the Check-in rate-plan cache. Do not rely on database collation
    // or SQL LTRIM/RTRIM (which does not remove every kind of whitespace).
    private async Task<IReadOnlyList<LookupOption>> LoadCategoryRatePlansAsync(
        SqlConnection cn, string hotelId, string categoryId, string categoryName,
        string userId, string role, CancellationToken ct)
    {
        var isCouncil = role.Equals("Council", StringComparison.OrdinalIgnoreCase);
        if (isCouncil)
        {
            var allowed = await CouncilRoomAccess.LoadAsync(cn, null, hotelId, userId, ct, categories: true);
            if (!allowed.Contains(categoryName)) return Array.Empty<LookupOption>();
        }

        // This wildcard is server-side only and the shared service always filters by
        // hotel and, for Council users, by UserRatePlanAccess. Return only this category.
        var plans = await _checkIn.GetRatePlansAsync(hotelId, "*", ct, isCouncil ? userId : null);
        var matches = MatchCategoryRatePlans(plans, new[] { categoryId, categoryName });
        if (matches.Count > 0) return matches;

        // Older properties may store the external category ID in category_plan while
        // the Create Reservation dropdown uses create_room.localcategoryid.
        var identities = await LoadCategoryIdentitiesAsync(cn, null, hotelId, ct);
        var aliases = identities
            .Where(x => SameCategoryKey(x.LocalId, categoryId) && SameCategoryKey(x.Name, categoryName))
            .Select(x => x.ExternalId);
        matches = MatchCategoryRatePlans(plans, aliases);
        if (matches.Count == 0)
            _logger.LogWarning("No matching reservation rate plans for hotel {HotelId}, category {CategoryId} ({CategoryName}); Council filter: {IsCouncil}.",
                hotelId, categoryId, categoryName, isCouncil);
        return matches;
    }

    private static bool SameCategoryKey(string? left, string? right)
        => !string.IsNullOrWhiteSpace(left) && !string.IsNullOrWhiteSpace(right)
            && string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyList<LookupOption> MatchCategoryRatePlans(
        IReadOnlyList<LookupOption> plans, IEnumerable<string> keys)
    {
        foreach (var key in keys.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var matches = plans.Where(x => !string.IsNullOrWhiteSpace(x.Value)
                && (SameCategoryKey(x.Meta, key) || SameCategoryKey(x.Meta2, key))
                && seen.Add(x.Value.Trim())).ToList();
            if (matches.Count > 0) return matches;
        }
        return Array.Empty<LookupOption>();
    }

    public Task<IReadOnlyList<LookupOption>> GetRoomsAsync(
        string hotelId,
        string userId,
        string categoryId,
        DateTime arrival,
        DateTime departure,
        CancellationToken ct = default, bool isCouncil = false)
        => _checkIn.GetRoomsAsync(hotelId, userId, categoryId, arrival, departure, null, ct, isCouncil);

    public async Task<RoomOccupancyLimitsResult> GetOccupancyLimitsAsync(
        string hotelId,
        string categoryId,
        CancellationToken ct = default)
    {
        var result = new RoomOccupancyLimitsResult();
        if (string.IsNullOrWhiteSpace(categoryId)) return result;
        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        const string sql = @"
SELECT TOP (1)
       ISNULL(Adult_Spaces,0) AS Adult_Spaces,
       ISNULL(Children_Spaces,0) AS Children_Spaces,
       ISNULL(Cot_Spaces,0) AS Cot_Spaces
FROM dbo.create_room
WHERE CONVERT(varchar(50),hotel_id)=@hotel
  AND CONVERT(varchar(100),localcategoryid)=@category;";
        await using var cmd = new SqlCommand(sql, cn);
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@category", SqlDbType.VarChar, 100).Value = categoryId.Trim();
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        if (await rd.ReadAsync(ct))
        {
            result.Adults = Math.Max(0, SafeInt(rd["Adult_Spaces"]));
            result.Children = Math.Max(0, SafeInt(rd["Children_Spaces"]));
            result.Infants = Math.Max(0, SafeInt(rd["Cot_Spaces"]));
        }
        return result;
    }

    public async Task<IReadOnlyList<CreateReservationGuestResult>> SearchGuestsAsync(
        string hotelId,
        string term,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(term) || term.Trim().Length < 2)
            return Array.Empty<CreateReservationGuestResult>();

        var matches = await _checkIn.SearchGuestSuggestionsAsync(hotelId, term.Trim(), ct);
        var output = new List<CreateReservationGuestResult>();
        foreach (var match in matches.Take(8))
        {
            GuestCheckInInput? detail = null;
            var lookup = !string.IsNullOrWhiteSpace(match.Phone) ? match.Phone : match.Email;
            if (!string.IsNullOrWhiteSpace(lookup))
            {
                try { detail = await _checkIn.GetGuestByPhoneOrEmailAsync(hotelId, lookup, ct); }
                catch { /* basic search data is still useful */ }
            }
            output.Add(new CreateReservationGuestResult
            {
                GuestName = detail?.FirstName ?? match.GuestName,
                LastName = detail?.LastName ?? match.LastName,
                Phone = detail?.Phone ?? match.Phone,
                Email = detail?.Email ?? match.Email,
                Address = detail?.Address ?? string.Empty,
                Country = detail?.Country ?? string.Empty,
                City = detail?.City ?? string.Empty,
                Identification = detail?.PassportNo ?? detail?.IdNumber ?? string.Empty,
                VatNo = detail?.VatNo ?? string.Empty,
                Company = detail?.Company ?? string.Empty
            });
        }
        return output;
    }

    // Use the same hotel-specific CompaniesTB writer as Check-In, so the same
    // dropdown options are available from both reservation workflows.
    public async Task<LookupOption> AddCompanyAsync(
        string hotelId, string userId, string name, CancellationToken ct = default)
    {
        EnsureSession(hotelId, userId);
        name = (name ?? string.Empty).Trim();
        if (name.Length is < 2 or > 180 || name.Any(char.IsControl) || name.Contains('<') || name.Contains('>'))
            throw new ArgumentException("Company name must be 2 to 180 valid characters.");
        var saved = await _checkIn.AddCompanyAsync(hotelId, new CompanySourceRequest { Value = name }, ct);
        if (!saved.Success)
            throw new InvalidOperationException(saved.Message);
        return new LookupOption { Value = name, Text = name };
    }

    public async Task<LookupOption> AddSourceAsync(
        string hotelId, string userId, string userName, string clientIp, string value, CancellationToken ct = default)
    {
        EnsureSession(hotelId, userId);
        var name = (value ?? string.Empty).Trim();
        if (name.Length is < 2 or > 80 || name.Any(char.IsControl) || name.Contains('<') || name.Contains('>'))
            throw new ArgumentException("Source name must be 2 to 80 valid characters.");

        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        await using (var exists = new SqlCommand("SELECT TOP 1 source FROM dbo.SourceTB WHERE CONVERT(varchar(50),hotel_id)=@hotel AND LOWER(LTRIM(RTRIM(source)))=LOWER(@source);", cn))
        {
            exists.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            exists.Parameters.Add("@source", SqlDbType.VarChar, 80).Value = name;
            var current = Convert.ToString(await exists.ExecuteScalarAsync(ct))?.Trim();
            if (!string.IsNullOrWhiteSpace(current)) return new LookupOption { Value = current, Text = current };
        }
        await using (var cmd = new SqlCommand(@"INSERT INTO dbo.SourceTB(source,hotel_id,systemUser,systemName,ipAddress)
VALUES(@source,@hotel,@user,@system,@ip);", cn))
        {
            cmd.Parameters.Add("@source", SqlDbType.VarChar, 80).Value = name;
            cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            cmd.Parameters.Add("@user", SqlDbType.VarChar, 180).Value = Clean(userName.Length > 0 ? userName : userId, 180);
            cmd.Parameters.Add("@system", SqlDbType.VarChar, 180).Value = Clean(Environment.MachineName, 180);
            cmd.Parameters.Add("@ip", SqlDbType.VarChar, 64).Value = Clean(clientIp, 64);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        return new LookupOption { Value = name, Text = name };
    }

    public async Task<PaymentLinkSendResult> SendPaymentLinkAsync(
        string hotelId, string regId, string toEmail, DateTime? deadline, string returnBaseUrl, CancellationToken ct = default)
    {
        regId = (regId ?? string.Empty).Trim();
        toEmail = (toEmail ?? string.Empty).Trim();
        if (regId.Length == 0) return PaymentLinkFail("Reservation reference is missing.");
        if (!IsValidEmail(toEmail)) return PaymentLinkFail("Enter a valid email address.");
        if (deadline.HasValue && deadline.Value <= _hotelClock.GetHotelNow(hotelId)) return PaymentLinkFail("Payment deadline must be in the future.");

        decimal due;
        string currencyCode = "GBP";
        await using (var cn = new SqlConnection(_connectionString))
        {
            await cn.OpenAsync(ct);
            await using (var cmd = new SqlCommand(@"SELECT TOP 1 ISNULL(remaining_amount,0) FROM dbo.PaymentsUpdateTB WHERE CONVERT(varchar(50),hotel_id)=@hotel AND reg_id=@reg;", cn))
            {
                cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
                var raw = await cmd.ExecuteScalarAsync(ct);
                if (raw == null || raw == DBNull.Value) return PaymentLinkFail("Reservation payment summary was not found.");
                due = SafeDecimal(raw);
            }
            if (deadline.HasValue)
            {
                await using var arr = new SqlCommand("SELECT TOP 1 ArrivalDate FROM dbo.NewReservationsTB WHERE CONVERT(varchar(50),hotel_id)=@hotel AND reg_id=@reg;", cn);
                arr.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                arr.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
                var rawArrival = await arr.ExecuteScalarAsync(ct);
                DateTime arrivalDate = default;
                bool arrivalOk;
                if (rawArrival is DateTime dt)
                {
                    arrivalDate = dt.Date;
                    arrivalOk = true;
                }
                else
                {
                    arrivalOk = DateTime.TryParseExact(Convert.ToString(rawArrival)?.Trim(), new[] { "MM-dd-yyyy", "yyyy-MM-dd", "dd/MM/yyyy" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out arrivalDate);
                }
                if (arrivalOk && deadline.Value > arrivalDate.Date.AddDays(1).AddTicks(-1))
                    return PaymentLinkFail("Payment deadline must be on or before the arrival date.");
            }
            await using (var cur = new SqlCommand("SELECT TOP 1 ISNULL(currency,'GBP') FROM dbo.HotelsSignUpTB WHERE CONVERT(varchar(50),hotel_id)=@hotel;", cn))
            {
                cur.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                currencyCode = NormalizeCurrencyCode(Convert.ToString(await cur.ExecuteScalarAsync(ct)));
            }
        }
        if (due <= 0m) return PaymentLinkFail("There is no outstanding balance for this reservation.");

        var checkout = await _checkIn.StripeCheckoutAsync(hotelId, new TerminalPaymentRequest
        {
            RegId = regId,
            VisitId = "add",
            Amount = due,
            Currency = currencyCode,
            ReturnBaseUrl = returnBaseUrl,
            Note = deadline.HasValue ? $"Reservation {regId} - pay by {deadline.Value:dd MMM yyyy HH:mm}" : $"Reservation {regId}",
            SecurityHold = false
        }, ct);
        if (!checkout.Success || string.IsNullOrWhiteSpace(checkout.CheckoutUrl))
            return PaymentLinkFail(checkout.Message.Length > 0 ? checkout.Message : "Unable to create the secure payment link.");

        var mail = await SendPaymentLinkEmailAsync(hotelId, toEmail, regId, due, currencyCode, checkout.CheckoutUrl, deadline, ct);
        return new PaymentLinkSendResult { Success = mail.Success, Message = mail.Message, CheckoutUrl = checkout.CheckoutUrl };
    }

    public async Task<CreateReservationQuoteResult> QuoteAsync(
        string hotelId,
        string userId,
        string role,
        CreateReservationQuoteRequest request,
        CancellationToken ct = default)
    {
        if (request == null)
            return FailQuote("Quote request is missing.");
        if (request.Rooms is < 1 or > 20) return FailQuote("Number of rooms must be between 1 and 20.");
        if (request.MonthlyRate is < 0m or > 10000000m) return FailQuote("Monthly rate is outside the permitted range.");
        if (request.RateOverride.HasValue && (request.RateOverride.Value <= 0m || request.RateOverride.Value > 10000000m))
            return FailQuote("Enter a room rate greater than zero and not exceeding 10,000,000.");
        if (request.Discount is < 0m or > 10000000m) return FailQuote("Discount is outside the permitted range.");
        if (request.DepartureDate.Date <= request.ArrivalDate.Date)
            return FailQuote("Departure date must be later than arrival date.");
        if ((request.DepartureDate.Date - request.ArrivalDate.Date).TotalDays > 730)
            return FailQuote("Stay cannot exceed 730 nights.");
        if (string.IsNullOrWhiteSpace(request.CategoryId))
            return FailQuote("Select a room category.");

        var rooms = request.Rooms;
        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        var settings = await LoadReservationSettingsAsync(cn, hotelId, userId, ct);
        if (role.Equals("Council", StringComparison.OrdinalIgnoreCase))
        {
            var allowed = await CouncilRoomAccess.LoadAsync(cn, null, hotelId, userId, ct, categories: true);
            var selectedCategory = await ResolveCategoryNameAsync(cn, null, hotelId, request.CategoryId, ct);
            if (!allowed.Contains(selectedCategory)) return FailQuote("You do not have access to the selected room category.");
        }

        decimal oneRoomRate;
        int stayCount;
        string stayUnit;
        if (settings.IsMonthWise)
        {
            stayCount = CalculateMonthCount(request.ArrivalDate.Date, request.DepartureDate.Date);
            stayUnit = "Months";
            oneRoomRate = Math.Round(Math.Max(0m, request.MonthlyRate) * stayCount, 2, MidpointRounding.AwayFromZero);
            if (oneRoomRate <= 0)
                return FailQuote("Enter a monthly room rate greater than zero.");
        }
        else
        {
            if (string.IsNullOrWhiteSpace(request.PlanId)) return FailQuote("Select a rate plan.");
            var categoryName = await ResolveCategoryNameAsync(cn, null, hotelId, request.CategoryId, ct);
            if (categoryName.Length == 0) return FailQuote("The selected room category is no longer available.");
            var plans = await LoadCategoryRatePlansAsync(cn, hotelId, request.CategoryId, categoryName, userId, role, ct);
            var selectedPlan = plans.FirstOrDefault(x => x.Value.Equals(request.PlanId.Trim(), StringComparison.OrdinalIgnoreCase));
            if (selectedPlan == null)
                return FailQuote("The selected rate plan is not available for this category or you do not have access to it.");

            var quote = await _checkIn.GetRateQuoteAsync(hotelId, new RateQuoteRequest
            {
                // Use the selected plan's category key, just as Check-in does.
                CategoryId = !string.IsNullOrWhiteSpace(selectedPlan.Meta) ? selectedPlan.Meta
                    : !string.IsNullOrWhiteSpace(selectedPlan.Meta2) ? selectedPlan.Meta2 : request.CategoryId.Trim(),
                PlanId = request.PlanId.Trim(),
                ArrivalDate = request.ArrivalDate.Date,
                DepartureDate = request.DepartureDate.Date
            }, ct);
            oneRoomRate = quote.Total;
            stayCount = quote.StayCount;
            stayUnit = quote.StayUnit;
            if (oneRoomRate <= 0)
                return FailQuote("No rate is configured for the selected category, plan and dates.");
        }

        // Keep resolving the selected category, plan, and stay dates; a custom rate changes
        // only the quoted amount, not the plan or any hotel's configured rate settings.
        var configuredRate = Math.Round(oneRoomRate * rooms, 2, MidpointRounding.AwayFromZero);
        var rate = request.RateOverride.HasValue
            ? Math.Round(request.RateOverride.Value, 2, MidpointRounding.AwayFromZero)
            : configuredRate;
        var discount = settings.HasDiscount ? Math.Clamp(request.Discount, 0m, rate) : 0m;
        // Discount reduces the taxable base BEFORE GST/VAT and bed tax.
        // Shared by the live Quote endpoint and the Create transaction, so UI
        // totals and stored payments rows cannot diverge.
        var taxableRate = Math.Max(0m, rate - discount);
        var gst = settings.HasPrimaryTaxConfigured && settings.HasGst && request.ApplyGst
            ? Math.Round(taxableRate * settings.GstPercent / 100m, 2, MidpointRounding.AwayFromZero)
            : 0m;
        var bed = settings.HasBedTaxConfigured && settings.HasBedTax && request.ApplyBedTax
            ? Math.Round(taxableRate * settings.BedTaxPercent / 100m, 2, MidpointRounding.AwayFromZero)
            : 0m;

        return new CreateReservationQuoteResult
        {
            Success = true,
            Rate = rate,
            Discount = discount,
            GstAmount = gst,
            BedTaxAmount = bed,
            Total = Math.Round(Math.Max(0m, rate + gst + bed - discount), 2, MidpointRounding.AwayFromZero),
            StayCount = stayCount,
            StayUnit = stayUnit
        };
    }

    public async Task<CreateReservationResult> CreateAsync(
        string hotelId,
        string hotelName,
        string userId,
        string userName,
        string role,
        string hotelRole,
        string clientIp,
        CreateReservationRequest request,
        CancellationToken ct = default)
    {
        EnsureSession(hotelId, userId);
        request ??= new CreateReservationRequest();
        request.FirstName = (request.FirstName ?? string.Empty).Trim();
        request.LastName = (request.LastName ?? string.Empty).Trim();
        request.Phone = (request.Phone ?? string.Empty).Trim();
        request.Email = (request.Email ?? string.Empty).Trim();
        request.Source = (request.Source ?? string.Empty).Trim();
        request.PaymentLinkEmail = (request.PaymentLinkEmail ?? string.Empty).Trim();
        if (request.FirstName.Length is < 1 or > 60) return FailCreate("First name is required and cannot exceed 60 characters.");
        if (request.LastName.Length > 60) return FailCreate("Last name cannot exceed 60 characters.");
        if (request.Phone.Length > 0 && !IsValidPhone(request.Phone)) return FailCreate("Enter a valid phone number.");
        if (request.Email.Length > 120 || (request.Email.Length > 0 && !IsValidEmail(request.Email))) return FailCreate("Enter a valid email address.");
        if (request.Source.Length is < 2 or > 80) return FailCreate("Booking source is required and must be 2 to 80 characters.");
        if (request.DepartureDate.Date <= request.ArrivalDate.Date) return FailCreate("Departure date must be later than arrival date.");
        if ((request.DepartureDate.Date - request.ArrivalDate.Date).TotalDays > 730) return FailCreate("Stay cannot exceed 730 nights.");
        if (request.Rooms == null || request.Rooms.Count == 0) return FailCreate("Please add at least one room before creating the reservation.");
        if (request.Rooms.Count > 50) return FailCreate("A reservation cannot contain more than 50 room rows.");
        // Only provisional reservations are subject to a payment deadline.
        // Normal and historical confirmed reservations must not be blocked by a
        // deadline accidentally supplied by an older client or browser.
        if (request.IsProvisional)
        {
            if (request.ArrivalDate.Date < _hotelClock.GetHotelToday(hotelId))
                return FailCreate("Historical reservations cannot be provisional. Please create a confirmed reservation.");
            if (!request.PaymentDeadline.HasValue)
                return FailCreate("Payment deadline is required for provisional reservations.");
            var hotelNowForDeadline = _hotelClock.GetHotelNow(hotelId);
            if (request.PaymentDeadline.Value <= hotelNowForDeadline)
                return FailCreate("Payment deadline must be in the future.");
            if (request.PaymentDeadline.Value > request.ArrivalDate.Date.AddDays(1).AddTicks(-1))
                return FailCreate("Payment deadline must be on or before the arrival date.");
        }
        else
        {
            request.PaymentDeadline = null;
        }
        if (request.SendPaymentLink && !IsValidEmail(request.PaymentLinkEmail)) return FailCreate("Enter a valid payment-link email address.");

        await using var settingsConnection = new SqlConnection(_connectionString);
        await settingsConnection.OpenAsync(ct);
        var settings = await LoadReservationSettingsAsync(settingsConnection, hotelId, userId, ct);

        await using (var sourceCheck = new SqlCommand("SELECT COUNT(*) FROM dbo.SourceTB WHERE CONVERT(varchar(50),hotel_id)=@hotel AND LTRIM(RTRIM(source))=@source;", settingsConnection))
        {
            sourceCheck.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            sourceCheck.Parameters.Add("@source", SqlDbType.VarChar, 80).Value = request.Source;
            if (Convert.ToInt32(await sourceCheck.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) == 0) return FailCreate("The selected booking source is no longer available.");
        }

        if (!settings.HasProvisional)
        {
            request.IsProvisional = false;
            request.PaymentDeadline = null;
        }

        if (!settings.HasRoomShuffle) request.ShuffleType = "Manual";
        request.ShuffleType = request.ShuffleType.Equals("Auto", StringComparison.OrdinalIgnoreCase) ? "Auto" : "Manual";
        if (!settings.HasReservationType) request.ReservationMode = "Individual";
        request.ReservationMode = request.ReservationMode.Equals("Group", StringComparison.OrdinalIgnoreCase) ? "Group" : "Individual";

        // New Reservation never receives money. Full balance remains due until the payment link or a later payment flow is completed.
        const decimal advance = 0m;
        var paymentMethod = request.SendPaymentLink ? "Payment Link" : string.Empty;

        var validatedRooms = new List<ValidatedRoom>();
        foreach (var item in request.Rooms)
        {
            var result = await ValidateAndQuoteRoomAsync(
                settingsConnection, hotelId, userId, request, item, settings, role, ct);
            if (!result.Success) return FailCreate(result.Message);
            validatedRooms.Add(result.Room!);
        }

        var grandTotal = Math.Round(validatedRooms.Sum(x => x.Total), 2, MidpointRounding.AwayFromZero);

        var totalAdults = validatedRooms.Sum(x => Math.Max(1, x.Count) * Math.Max(0, x.Adults));
        var totalMinors = validatedRooms.Sum(x => Math.Max(1, x.Count) * (Math.Max(0, x.Children) + Math.Max(0, x.Infants)));
        if (totalAdults + totalMinors == 0) totalAdults = 1;

        var hotelNow = _hotelClock.GetHotelNow(hotelId);
        var status = request.IsProvisional ? "provisional" : "reservation";
        var systemName = Environment.MachineName ?? string.Empty;

        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        string regId;
        try
        {
            if (!await CorporateLedgerSql.ValidSelectionAsync(cn,tx,hotelId,"",request.Company,ct))
                return await RollbackFail(tx,"Select an active company for this hotel.");
            regId = await GenerateRegistrationIdAsync(cn, tx, hotelId, hotelNow, ct);

            // Re-check room capacity and physical room availability inside the transaction.
            var selectedAssignments = new List<(string RoomNo, DateTime Arrival, DateTime Departure)>();
            var isCouncil = role.Equals("Council", StringComparison.OrdinalIgnoreCase);
            var councilRooms = isCouncil ? await CouncilRoomAccess.LoadAsync(cn, tx, hotelId, userId, ct) : null;
            var councilCategories = isCouncil ? await CouncilRoomAccess.LoadAsync(cn, tx, hotelId, userId, ct, categories: true) : null;
            foreach (var room in validatedRooms)
            {
                var occupancy = await GetOccupancyLimitsAsync(cn, tx, hotelId, room.CategoryId, ct);
                if (room.Adults > occupancy.Adults || room.Children > occupancy.Children || room.Infants > occupancy.Infants)
                {
                    return await RollbackFail(tx,
                        $"Room occupancy exceeds the category setting for {room.CategoryName}: " +
                        $"Adults {room.Adults}/{occupancy.Adults}, Children {room.Children}/{occupancy.Children}, Infants {room.Infants}/{occupancy.Infants}.");
                }

                if (councilCategories != null && !councilCategories.Contains(room.CategoryName))
                    return await RollbackFail(tx, $"You do not have access to {room.CategoryName}.");
                room.AssignedRooms.Clear();
                if (request.ShuffleType.Equals("Manual", StringComparison.OrdinalIgnoreCase))
                {
                    var requestedRoom = (room.RoomNo ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? string.Empty;
                    if (requestedRoom.Length == 0)
                        return await RollbackFail(tx, $"Select a room number for {room.CategoryName}.");
                    if (councilRooms != null && !councilRooms.Contains(requestedRoom))
                        return await RollbackFail(tx, $"Room {requestedRoom} is not assigned to your council account.");
                    if (selectedAssignments.Any(x =>
                        x.RoomNo.Equals(requestedRoom, StringComparison.OrdinalIgnoreCase) &&
                        x.Arrival < room.DepartureDate && room.ArrivalDate < x.Departure))
                        return await RollbackFail(tx, $"Room {requestedRoom} has already been selected for overlapping dates in this reservation.");
                    if (!await IsRoomAvailableAsync(cn, tx, hotelId, room.CategoryName, requestedRoom, room.ArrivalDate, room.DepartureDate, ct))
                        return await RollbackFail(tx, $"Room {requestedRoom} is no longer available for the selected dates.");
                    room.AssignedRooms.Add(requestedRoom);
                    selectedAssignments.Add((requestedRoom, room.ArrivalDate, room.DepartureDate));
                }
                else
                {
                    // Deliberate safety difference from the legacy WebForms Auto Shuffle:
                    // this MVC creation flow does not relocate an already-saved reservation.
                    // It assigns rooms that are currently free and leaves any shortage UNASSIGNED.
                    var excluded = selectedAssignments
                        .Where(x => x.Arrival < room.DepartureDate && room.ArrivalDate < x.Departure)
                        .Select(x => x.RoomNo)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var available = await GetAvailableRoomsAsync(cn, tx, hotelId, room.CategoryName, room.ArrivalDate, room.DepartureDate, room.Count, excluded, ct, isCouncil ? userId : null);
                    room.AssignedRooms.AddRange(available);
                    foreach (var assigned in available)
                        selectedAssignments.Add((assigned, room.ArrivalDate, room.DepartureDate));
                    while (room.AssignedRooms.Count < room.Count)
                        room.AssignedRooms.Add("UNASSIGNED");
                }
            }

            await InsertReservationAsync(
                cn, tx, hotelId, userId, userName, role, request, validatedRooms,
                totalAdults, totalMinors, advance, paymentMethod, status, clientIp, systemName, hotelNow, regId, ct);

            foreach (var room in validatedRooms)
                await InsertRoomChargesAsync(cn, tx, hotelId, userId, userName, clientIp, systemName, status, request.ShuffleType, regId, room, hotelNow, ct);

            foreach (var room in validatedRooms)
                await InsertReservationRatesAsync(cn, tx, hotelId, regId, room, ct);

            await UpsertPaymentSummaryAsync(cn, tx, hotelId, userId, userName, clientIp, systemName, request, regId, grandTotal, validatedRooms.Sum(x => x.Discount), advance, paymentMethod, hotelNow, ct);
            await InsertReservationLogAsync(cn, tx, hotelId, userId, userName, clientIp, systemName, request, validatedRooms, regId, grandTotal, hotelNow, ct);

            // Retain legacy expirydate for older screens, but persist the full hotel-local
            // deadline for minute-accurate automatic expiry and calendar display.
            // Install Database/ProvisionalReservation_Migration.sql BEFORE deployment.
            if (request.IsProvisional && request.PaymentDeadline.HasValue)
            {
                await using var deadlineCmd = new SqlCommand(@"
MERGE dbo.ProvisionalReservationDeadlines WITH (HOLDLOCK) AS target
USING (SELECT @hotel AS hotel_id, @reg AS reg_id) AS src
ON target.hotel_id=src.hotel_id AND target.reg_id=src.reg_id
WHEN MATCHED THEN UPDATE SET deadline_at=@deadline
WHEN NOT MATCHED THEN
  INSERT(hotel_id,reg_id,deadline_at,created_at)
  VALUES(@hotel,@reg,@deadline,SYSUTCDATETIME());", cn, tx);
                deadlineCmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                deadlineCmd.Parameters.Add("@reg", SqlDbType.VarChar, 100).Value = regId;
                deadlineCmd.Parameters.Add("@deadline", SqlDbType.DateTime2).Value = request.PaymentDeadline.Value;
                await deadlineCmd.ExecuteNonQueryAsync(ct);
            }

            await tx.CommitAsync(ct);
        }
        catch (Exception ex)
        {
            try { await tx.RollbackAsync(CancellationToken.None); } catch { }
            _logger.LogError(ex, "New reservation creation failed for hotel {HotelId}.", hotelId);
            return FailCreate("Reservation could not be created. " + ex.Message);
        }

        // Yield, its RateUploadHistoryTB audit, and channel/availability synchronization
        // must run outside the HTTP request. The already-registered hosted worker
        // executes Yield first, then the existing availability refresh, in job order.
        // Do not call YieldBackgroundService.RunYieldForDateRange() directly here:
        // that blocks the success response even though the reservation was committed.
        var hotelToday = _hotelClock.GetHotelToday(hotelId);
        var minRoomArrival = validatedRooms.Min(x => x.ArrivalDate).Date;
        var maxRoomDeparture = validatedRooms.Max(x => x.DepartureDate).Date;
        // Historical-only bookings must not retroactively trigger live channel uploads/Yield.
        // A stay that spans today still updates only today and the future.
        if (maxRoomDeparture > hotelToday)
        try
        {
            var queued = _availabilityQueue.Queue(new AvailabilityAutoUpdateJob(
                hotelId, hotelName ?? string.Empty, userId, userName ?? string.Empty,
                clientIp ?? string.Empty, minRoomArrival < hotelToday ? hotelToday : minRoomArrival,
                maxRoomDeparture, "0", RunReservationYield: true));
            if (!queued)
            {
                // Reservation is already committed. Do not tell the user to resubmit
                // the booking: that could create a duplicate reservation.
                _logger.LogError(
                    "Reservation {RegId} created for hotel {HotelId}, but the post-booking Yield/Availability queue is full. Manual retry of Yield and channel update is required.",
                    regId, hotelId);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Reservation {RegId} saved, but Yield/Availability processing could not be queued. Manual retry is required.", regId);
        }

        // Reservation is already saved. Each notification is independent; an SMTP
        // failure must NEVER report a failed booking and encourage a duplicate save.
        (string Guest, string Hotel) notifications;
        try
        {
            notifications = await SendCreationNotificationsAsync(
                hotelId, hotelName, regId, request, validatedRooms, grandTotal);
        }
        catch (Exception ex)
        {
            // The reservation is COMMITTED: never return HTTP 500 for an email error.
            _logger.LogError(ex, "Reservation {RegId} saved but confirmation notifications failed.", regId);
            notifications = (string.IsNullOrWhiteSpace(request.Email) ? "Skipped (recipient email missing)" : "Failed (check server logs)", "Failed (check server logs)");
        }
        return new CreateReservationResult
        {
            Success = true,
            Message = "Reservation created successfully.",
            RegistrationId = regId,
            GrandTotal = grandTotal,
            GuestEmailStatus = notifications.Guest,
            HotelEmailStatus = notifications.Hotel,
            // Stay on the Create Reservation screen after success.
            // The client clears the form and shows the confirmation message.
            RedirectUrl = string.Empty
        };
    }

    private async Task<RoomValidationResult> ValidateAndQuoteRoomAsync(
        SqlConnection cn,
        string hotelId,
        string userId,
        CreateReservationRequest request,
        CreateReservationRoomRequest item,
        ReservationSettings settings,
        string role,
        CancellationToken ct)
    {
        item ??= new CreateReservationRoomRequest();
        var categoryId = (item.CategoryId ?? string.Empty).Trim();
        item.GuestName = (item.GuestName ?? string.Empty).Trim();
        if (categoryId.Length == 0) return RoomValidationResult.Fail("Each room must have a room category.");
        if (item.GuestName.Length > 120) return RoomValidationResult.Fail("Guest name cannot exceed 120 characters.");
        if (item.Count is < 1 or > 20) return RoomValidationResult.Fail("Number of rooms must be between 1 and 20.");
        if (item.Adults < 1) return RoomValidationResult.Fail("Each room requires at least one adult.");

        var categoryName = await ResolveCategoryNameAsync(cn, null, hotelId, categoryId, ct);
        if (categoryName.Length == 0) return RoomValidationResult.Fail("The selected room category is no longer available.");

        var arrival = item.ArrivalDate == default ? request.ArrivalDate.Date : item.ArrivalDate.Date;
        var departure = item.DepartureDate == default ? request.DepartureDate.Date : item.DepartureDate.Date;
        if (!request.ReservationMode.Equals("Group", StringComparison.OrdinalIgnoreCase) || request.GroupSameDates)
        {
            arrival = request.ArrivalDate.Date;
            departure = request.DepartureDate.Date;
        }
        if (departure <= arrival) return RoomValidationResult.Fail($"Invalid stay dates for {categoryName}.");
        if ((departure - arrival).TotalDays > 730) return RoomValidationResult.Fail($"Stay cannot exceed 730 nights for {categoryName}.");

        var count = request.ShuffleType.Equals("Manual", StringComparison.OrdinalIgnoreCase) ? 1 : item.Count;
        var limits = await GetOccupancyLimitsAsync(cn, null, hotelId, categoryId, ct);
        if (limits.Adults == 0 && limits.Children == 0 && limits.Infants == 0)
            return RoomValidationResult.Fail($"Room occupancy settings are not configured for {categoryName}.");
        if (item.Adults > limits.Adults || item.Children > limits.Children || item.Infants > limits.Infants)
            return RoomValidationResult.Fail($"Room occupancy exceeds the category setting for {categoryName}.");

        var planId = settings.IsMonthWise ? "MONTHLY" : (item.PlanId ?? string.Empty).Trim();
        if (!settings.IsMonthWise && planId.Length == 0)
            return RoomValidationResult.Fail($"Select a rate plan for {categoryName}.");
        var planName = "MONTHLY";
        if (!settings.IsMonthWise)
        {
            var plans = await LoadCategoryRatePlansAsync(cn, hotelId, categoryId, categoryName, userId, role, ct);
            planName = plans.FirstOrDefault(x => x.Value.Equals(planId, StringComparison.OrdinalIgnoreCase))?.Text ?? string.Empty;
        }
        if (!settings.IsMonthWise && planName.Length == 0)
            return RoomValidationResult.Fail($"The selected rate plan is no longer available for {categoryName}.");

        var quote = await QuoteAsync(hotelId, userId, role, new CreateReservationQuoteRequest
        {
            CategoryId = categoryId,
            PlanId = settings.IsMonthWise ? string.Empty : planId,
            Rooms = count,
            ArrivalDate = arrival,
            DepartureDate = departure,
            MonthlyRate = item.MonthlyRate,
            RateOverride = item.RateOverride,
            Discount = item.Discount,
            ApplyGst = item.ApplyGst,
            ApplyBedTax = item.ApplyBedTax
        }, ct);
        if (!quote.Success) return RoomValidationResult.Fail($"{categoryName}: {quote.Message}");

        return RoomValidationResult.Ok(new ValidatedRoom
        {
            CategoryId = categoryId,
            CategoryName = categoryName,
            PlanId = planId,
            PlanName = planName,
            Count = count,
            RoomNo = item.RoomNo ?? string.Empty,
            GuestName = (item.GuestName ?? string.Empty).Trim(),
            ArrivalDate = arrival,
            DepartureDate = departure,
            Rate = quote.Rate,
            Discount = quote.Discount,
            Gst = quote.GstAmount,
            BedTax = quote.BedTaxAmount,
            Total = quote.Total,
            StayCount = quote.StayCount,
            Adults = Math.Max(0, item.Adults),
            Children = Math.Max(0, item.Children),
            Infants = Math.Max(0, item.Infants)
        });
    }

    private async Task InsertReservationAsync(
        SqlConnection cn, SqlTransaction tx, string hotelId, string userId, string userName, string role,
        CreateReservationRequest request, IReadOnlyList<ValidatedRoom> rooms,
        int adults, int minors, decimal advance, string method, string status,
        string clientIp, string systemName, DateTime now, string regId, CancellationToken ct)
    {
        const string sql = @"
INSERT INTO dbo.NewReservationsTB
(cb_status, ArrivalDate, dept_date, res_status, reg_id, GuestName, LastName, visa, vatno, Address, Country, City,
 number_of_adult, number_of_minor, Email, PhoneNo, Agency, Status, hotel_id, user_id,
 advance_paid, payment_method, ipAddress, systemUser, systemName, isupdateavailibilty, noofrooms,
 shuffle_type, expirydate, createdRole, CreatedAt, CreatedDate, reservtype)
VALUES
('1', @arrival, @departure, @status, @reg, @first, @last, @identification, @vatno, @address, @country, @city,
 @adults, @minors, @email, @phone, @source, @company, @hotel, @userId,
 @advance, @method, @ip, @systemUser, @systemName, '1', @roomCounts,
 @shuffle, @expiry, @role, @createdAt, @createdDate, @reservationType);";

        await using var cmd = new SqlCommand(sql, cn, tx);
        cmd.Parameters.Add("@arrival", SqlDbType.VarChar, 10).Value = request.ArrivalDate.ToString("MM-dd-yyyy", CultureInfo.InvariantCulture);
        cmd.Parameters.Add("@departure", SqlDbType.VarChar, 10).Value = request.DepartureDate.ToString("MM-dd-yyyy", CultureInfo.InvariantCulture);
        cmd.Parameters.Add("@status", SqlDbType.VarChar, 30).Value = status;
        cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
        cmd.Parameters.Add("@first", SqlDbType.VarChar, 180).Value = Clean(request.FirstName, 180);
        cmd.Parameters.Add("@last", SqlDbType.VarChar, 180).Value = Clean(request.LastName, 180);
        cmd.Parameters.Add("@identification", SqlDbType.VarChar, 30).Value = Clean(request.Identification, 30);
        cmd.Parameters.Add("@vatno", SqlDbType.VarChar, 30).Value = Clean(request.VatNo, 30);
        cmd.Parameters.Add("@address", SqlDbType.VarChar, 500).Value = Clean(request.Address, 500);
        cmd.Parameters.Add("@country", SqlDbType.VarChar, 150).Value = Clean(request.Country, 150);
        cmd.Parameters.Add("@city", SqlDbType.VarChar, 150).Value = Clean(request.City, 150);
        cmd.Parameters.Add("@adults", SqlDbType.Int).Value = adults;
        cmd.Parameters.Add("@minors", SqlDbType.Int).Value = minors;
        cmd.Parameters.Add("@email", SqlDbType.VarChar, 180).Value = Clean(request.Email, 180);
        cmd.Parameters.Add("@phone", SqlDbType.VarChar, 80).Value = Clean(request.Phone, 80);
        cmd.Parameters.Add("@source", SqlDbType.VarChar, 180).Value = Clean(request.Source, 180);
        cmd.Parameters.Add("@company", SqlDbType.VarChar, 180).Value = Clean(request.Company, 180);
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@userId", SqlDbType.VarChar, 50).Value = userId;
        cmd.Parameters.Add("@advance", SqlDbType.Decimal).Value = advance;
        cmd.Parameters.Add("@method", SqlDbType.VarChar, 100).Value = method;
        cmd.Parameters.Add("@ip", SqlDbType.VarChar, 64).Value = Clean(clientIp, 64);
        cmd.Parameters.Add("@systemUser", SqlDbType.VarChar, 180).Value = Clean(userName, 180);
        cmd.Parameters.Add("@systemName", SqlDbType.VarChar, 180).Value = Clean(systemName, 180);
        cmd.Parameters.Add("@roomCounts", SqlDbType.VarChar, 1000).Value = string.Join(", ", rooms.Select(x => x.Count));
        cmd.Parameters.Add("@shuffle", SqlDbType.VarChar, 20).Value = request.ShuffleType;
        cmd.Parameters.Add("@expiry", SqlDbType.VarChar, 10).Value = request.IsProvisional && request.PaymentDeadline.HasValue
            ? request.PaymentDeadline.Value.ToString("MM-dd-yyyy", CultureInfo.InvariantCulture) : string.Empty;
        cmd.Parameters.Add("@role", SqlDbType.VarChar, 100).Value = Clean(role, 100);
        cmd.Parameters.Add("@createdAt", SqlDbType.DateTime).Value = now;
        cmd.Parameters.Add("@createdDate", SqlDbType.VarChar, 10).Value = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        cmd.Parameters.Add("@reservationType", SqlDbType.VarChar, 20).Value = request.ReservationMode;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task InsertRoomChargesAsync(
        SqlConnection cn, SqlTransaction tx, string hotelId, string userId, string userName,
        string clientIp, string systemName, string reservationStatus, string shuffleType,
        string regId, ValidatedRoom room, DateTime now, CancellationToken ct)
    {
        const string sql = @"
INSERT INTO dbo.payments
(currentdate, deductioninfo, descr, Type, NumberOfRoom, Rate, Charge, GST, Bed, Nights,
 totalamount, reg_id, payment_status, hid, cb_status, room_no, res_status, visit_id,
 hotel_id, ipAddress, systemUser, systemName, discount, suffle_type,
 category_id, rateplan, rateplanname, guestname, room_adults, room_children, room_infants, ArrivalDate, DepartureDate)
VALUES
(@currentdate, '0', 'Room Rent', @type, @numberOfRoom, @rate, '0', @gst, @bed, @nights,
 @total, @reg, 'unpaid', @userId, '1', @roomNo, @status, '',
 @hotel, @ip, @systemUser, @systemName, @discount, @shuffle,
 @categoryId, @planId, @planName, @guestName, @adults, @children, @infants, @arrival, @departure);";

        var divisor = Math.Max(1, room.AssignedRooms.Count);
        var perRoomRate = Math.Round(room.Rate / divisor, 2, MidpointRounding.AwayFromZero);
        var perRoomDiscount = Math.Round(room.Discount / divisor, 2, MidpointRounding.AwayFromZero);
        var perRoomGst = Math.Round(room.Gst / divisor, 2, MidpointRounding.AwayFromZero);
        var perRoomBed = Math.Round(room.BedTax / divisor, 2, MidpointRounding.AwayFromZero);
        var perRoomTotal = Math.Round(room.Total / divisor, 2, MidpointRounding.AwayFromZero);

        for (var i = 0; i < room.AssignedRooms.Count; i++)
        {
            // Put any rounding remainder on the last room so room rows sum to the quote exactly.
            var total = i == room.AssignedRooms.Count - 1
                ? room.Total - perRoomTotal * (divisor - 1) : perRoomTotal;
            var gst = i == room.AssignedRooms.Count - 1
                ? room.Gst - perRoomGst * (divisor - 1) : perRoomGst;
            var bed = i == room.AssignedRooms.Count - 1
                ? room.BedTax - perRoomBed * (divisor - 1) : perRoomBed;
            var discount = i == room.AssignedRooms.Count - 1
                ? room.Discount - perRoomDiscount * (divisor - 1) : perRoomDiscount;
            var rate = i == room.AssignedRooms.Count - 1
                ? room.Rate - perRoomRate * (divisor - 1) : perRoomRate;

            await using var cmd = new SqlCommand(sql, cn, tx);
            cmd.Parameters.Add("@currentdate", SqlDbType.DateTime).Value = now;
            cmd.Parameters.Add("@type", SqlDbType.VarChar, 180).Value = room.CategoryName;
            cmd.Parameters.Add("@numberOfRoom", SqlDbType.Int).Value = 1;
            cmd.Parameters.Add("@rate", SqlDbType.Decimal).Value = rate;
            cmd.Parameters.Add("@gst", SqlDbType.Decimal).Value = gst;
            cmd.Parameters.Add("@bed", SqlDbType.Decimal).Value = bed;
            cmd.Parameters.Add("@nights", SqlDbType.Int).Value = Math.Max(1, room.StayCount);
            cmd.Parameters.Add("@total", SqlDbType.Decimal).Value = total;
            cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
            cmd.Parameters.Add("@userId", SqlDbType.VarChar, 50).Value = userId;
            cmd.Parameters.Add("@roomNo", SqlDbType.VarChar, 100).Value = room.AssignedRooms[i];
            cmd.Parameters.Add("@status", SqlDbType.VarChar, 30).Value = reservationStatus;
            cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            cmd.Parameters.Add("@ip", SqlDbType.VarChar, 64).Value = Clean(clientIp, 64);
            cmd.Parameters.Add("@systemUser", SqlDbType.VarChar, 180).Value = Clean(userName, 180);
            cmd.Parameters.Add("@systemName", SqlDbType.VarChar, 180).Value = Clean(systemName, 180);
            cmd.Parameters.Add("@discount", SqlDbType.Decimal).Value = discount;
            cmd.Parameters.Add("@shuffle", SqlDbType.VarChar, 20).Value = shuffleType;
            cmd.Parameters.Add("@categoryId", SqlDbType.VarChar, 100).Value = room.CategoryId;
            cmd.Parameters.Add("@planId", SqlDbType.VarChar, 100).Value = room.PlanId;
            cmd.Parameters.Add("@planName", SqlDbType.VarChar, 180).Value = room.PlanName;
            cmd.Parameters.Add("@guestName", SqlDbType.VarChar, 180).Value = room.GuestName;
            cmd.Parameters.Add("@adults", SqlDbType.Int).Value = room.Adults;
            cmd.Parameters.Add("@children", SqlDbType.Int).Value = room.Children;
            cmd.Parameters.Add("@infants", SqlDbType.Int).Value = room.Infants;
            cmd.Parameters.Add("@arrival", SqlDbType.VarChar, 10).Value = room.ArrivalDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            cmd.Parameters.Add("@departure", SqlDbType.VarChar, 10).Value = room.DepartureDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }

    private static async Task InsertReservationRatesAsync(
        SqlConnection cn, SqlTransaction tx, string hotelId, string regId,
        ValidatedRoom room, CancellationToken ct)
    {
        // Keep NewReservationRate populated for both daily and monthly properties, matching
        // the legacy page. For monthly stays this remains an audit snapshot across stay dates.
        var nights = Math.Max(1, (room.DepartureDate.Date - room.ArrivalDate.Date).Days);
        var perNight = Math.Round(room.Total / nights, 2, MidpointRounding.AwayFromZero);
        const string sql = @"
IF NOT EXISTS
(
    SELECT 1 FROM dbo.NewReservationRate
    WHERE reg_id=@reg AND rate_date=@date AND hotel_id=@hotel AND plan_name=@plan AND category_id=@category
)
INSERT INTO dbo.NewReservationRate(reg_id,rate_date,rate,hotel_id,plan_name,category_id)
VALUES(@reg,@date,@rate,@hotel,@plan,@category);";
        for (var d = room.ArrivalDate.Date; d < room.DepartureDate.Date; d = d.AddDays(1))
        {
            await using var cmd = new SqlCommand(sql, cn, tx);
            cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
            cmd.Parameters.Add("@date", SqlDbType.VarChar, 10).Value = d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            cmd.Parameters.Add("@rate", SqlDbType.Decimal).Value = perNight;
            cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            cmd.Parameters.Add("@plan", SqlDbType.VarChar, 100).Value = room.PlanId;
            cmd.Parameters.Add("@category", SqlDbType.VarChar, 100).Value = room.CategoryId;
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }

    private static async Task UpsertPaymentSummaryAsync(
        SqlConnection cn, SqlTransaction tx, string hotelId, string userId, string userName,
        string clientIp, string systemName, CreateReservationRequest request, string regId,
        decimal grandTotal, decimal totalDiscount, decimal paid, string paymentMethod, DateTime now, CancellationToken ct)
    {
        var remaining = Math.Max(0m, grandTotal - paid);
        if (paid > 0m)
        {
            const string logSql = @"
INSERT INTO dbo.PaymentsLogTB
(visit_id,status,arrival_date,reg_id,currentdate,name,paid_amount,payment_method,user_id,hotel_id,cb_status,ipAddress,systemUser,systemName)
VALUES('add','reservation',@arrival,@reg,@now,@name,@paid,@method,@user,@hotel,'1',@ip,@systemUser,@systemName);";
            await using var log = new SqlCommand(logSql, cn, tx);
            log.Parameters.Add("@arrival", SqlDbType.VarChar, 10).Value = request.ArrivalDate.ToString("MM-dd-yyyy", CultureInfo.InvariantCulture);
            log.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
            log.Parameters.Add("@now", SqlDbType.DateTime).Value = now;
            log.Parameters.Add("@name", SqlDbType.VarChar, 360).Value = Clean((request.FirstName + " " + request.LastName).Trim(), 360);
            log.Parameters.Add("@paid", SqlDbType.Decimal).Value = paid;
            log.Parameters.Add("@method", SqlDbType.VarChar, 100).Value = paymentMethod;
            log.Parameters.Add("@user", SqlDbType.VarChar, 50).Value = userId;
            log.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            log.Parameters.Add("@ip", SqlDbType.VarChar, 64).Value = Clean(clientIp, 64);
            log.Parameters.Add("@systemUser", SqlDbType.VarChar, 180).Value = Clean(userName, 180);
            log.Parameters.Add("@systemName", SqlDbType.VarChar, 180).Value = Clean(systemName, 180);
            await log.ExecuteNonQueryAsync(ct);
        }

        const string upsert = @"
IF EXISTS(SELECT 1 FROM dbo.PaymentsUpdateTB WHERE reg_id=@reg AND hotel_id=@hotel)
BEGIN
 UPDATE dbo.PaymentsUpdateTB
 SET arrival_date=@arrival,departure_date=@departure,currentdate=@now,name=@name,
     grand_total=@grand,room_security=ISNULL(room_security,0),payable=@grand,
     paid_amount=@paid,remaining_amount=@remaining,payment_method=@method,
     status=@status,visit_id='add',user_id=@user,systemUser=@systemUser,
     systemName=@systemName,ipAddress=@ip,discount=@discount
 WHERE reg_id=@reg AND hotel_id=@hotel;
END
ELSE
BEGIN
 INSERT INTO dbo.PaymentsUpdateTB
 (arrival_date,departure_date,currentdate,name,grand_total,room_security,payable,paid_amount,remaining_amount,
  payment_method,status,visit_id,user_id,hotel_id,systemUser,systemName,ipAddress,reg_id,discount)
 VALUES(@arrival,@departure,@now,@name,@grand,0,@grand,@paid,@remaining,@method,@status,'add',@user,@hotel,
        @systemUser,@systemName,@ip,@reg,@discount);
END";
        await using var cmd = new SqlCommand(upsert, cn, tx);
        cmd.Parameters.Add("@arrival", SqlDbType.VarChar, 10).Value = request.ArrivalDate.ToString("MM-dd-yyyy", CultureInfo.InvariantCulture);
        cmd.Parameters.Add("@departure", SqlDbType.VarChar, 10).Value = request.DepartureDate.ToString("MM-dd-yyyy", CultureInfo.InvariantCulture);
        cmd.Parameters.Add("@now", SqlDbType.DateTime).Value = now;
        cmd.Parameters.Add("@name", SqlDbType.VarChar, 360).Value = Clean((request.FirstName + " " + request.LastName).Trim(), 360);
        cmd.Parameters.Add("@grand", SqlDbType.Decimal).Value = grandTotal;
        cmd.Parameters.Add("@paid", SqlDbType.Decimal).Value = paid;
        cmd.Parameters.Add("@remaining", SqlDbType.Decimal).Value = remaining;
        cmd.Parameters.Add("@method", SqlDbType.VarChar, 100).Value = paymentMethod;
        cmd.Parameters.Add("@user", SqlDbType.VarChar, 50).Value = userId;
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@systemUser", SqlDbType.VarChar, 180).Value = Clean(userName, 180);
        cmd.Parameters.Add("@systemName", SqlDbType.VarChar, 180).Value = Clean(systemName, 180);
        cmd.Parameters.Add("@ip", SqlDbType.VarChar, 64).Value = Clean(clientIp, 64);
        cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
        cmd.Parameters.Add("@discount", SqlDbType.Decimal).Value = Math.Max(0m, totalDiscount);
        cmd.Parameters.Add("@status", SqlDbType.VarChar, 30).Value = request.IsProvisional ? "provisional" : "reservation";
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task InsertReservationLogAsync(
        SqlConnection cn, SqlTransaction tx, string hotelId, string userId, string userName,
        string clientIp, string systemName, CreateReservationRequest request,
        IReadOnlyList<ValidatedRoom> rooms, string regId, decimal grandTotal, DateTime now, CancellationToken ct)
    {
        const string sql = @"
INSERT INTO dbo.Reserv_log
(reg_id,descp,user_id,username,hotel_id,status,ipAddress,systemname,createdat,date)
VALUES(@reg,@description,@user,@username,@hotel,'Reservation',@ip,@system,@created,@date);";
        var roomText = string.Join(",", rooms.SelectMany(x => x.AssignedRooms));
        // Short, useful Guest History entry. Reg ID/user/date are already separate audit columns.
        var description = $"Reservation created | Guest: {request.FirstName} {request.LastName} | " +
                          $"Stay: {request.ArrivalDate:dd MMM yyyy} to {request.DepartureDate:dd MMM yyyy} | " +
                          $"Rooms: {roomText} | Total: {grandTotal:0.00}";
        await using var cmd = new SqlCommand(sql, cn, tx);
        cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
        cmd.Parameters.Add("@description", SqlDbType.NVarChar, -1).Value = description;
        cmd.Parameters.Add("@user", SqlDbType.VarChar, 50).Value = userId;
        cmd.Parameters.Add("@username", SqlDbType.VarChar, 180).Value = Clean(userName, 180);
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@ip", SqlDbType.VarChar, 64).Value = Clean(clientIp, 64);
        cmd.Parameters.Add("@system", SqlDbType.VarChar, 180).Value = Clean(systemName, 180);
        cmd.Parameters.Add("@created", SqlDbType.DateTime).Value = now;
        cmd.Parameters.Add("@date", SqlDbType.VarChar, 10).Value = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<string> GenerateRegistrationIdAsync(
        SqlConnection cn, SqlTransaction tx, string hotelId, DateTime now, CancellationToken ct)
    {
        const string existsSql = @"
SELECT CASE WHEN EXISTS(SELECT 1 FROM dbo.GuestInformationLogTB WHERE hotel_id=@hotel AND reg_id=@reg)
              OR EXISTS(SELECT 1 FROM dbo.NewReservationsTB WHERE hotel_id=@hotel AND reg_id=@reg)
            THEN 1 ELSE 0 END;";
        for (var i = 0; i < 60; i++)
        {
            var reg = now.AddSeconds(i).ToString("yyMMddHHmmss", CultureInfo.InvariantCulture);
            await using var cmd = new SqlCommand(existsSql, cn, tx);
            cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = reg;
            var exists = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) == 1;
            if (!exists) return reg;
        }
        return now.ToString("yyMMddHHmmssfff", CultureInfo.InvariantCulture);
    }

    private async Task<bool> IsRoomAvailableAsync(
        SqlConnection cn, SqlTransaction tx, string hotelId, string categoryName, string roomNo,
        DateTime arrival, DateTime departure, CancellationToken ct)
    {
        const string sql = @"
SELECT CASE WHEN EXISTS
(
 SELECT 1
 FROM dbo.RoomsTB rt
 LEFT JOIN dbo.RoomBlocksTB rb
   ON rb.HotelID=rt.Hotel_id AND LTRIM(RTRIM(rb.RoomNo))=LTRIM(RTRIM(rt.room_no))
  AND rb.IsActive=1 AND CAST(rb.BlockStartDate AS date)<@dep
  AND @arr<DATEADD(day,1,CAST(ISNULL(rb.BlockEndDate,'9999-12-31') AS date))
 WHERE CONVERT(varchar(50),rt.Hotel_id)=@hotel
   AND LTRIM(RTRIM(ISNULL(rt.room_category,'')))=@category
   AND LTRIM(RTRIM(ISNULL(rt.room_no,'')))=@room
   AND rb.BlockID IS NULL
   AND NOT EXISTS
   (
     SELECT 1 FROM dbo.payments p
     WHERE CONVERT(varchar(50),p.hotel_id)=@hotel
       AND LTRIM(RTRIM(ISNULL(p.descr,'')))='Room Rent'
       AND
       (
           LOWER(LTRIM(RTRIM(ISNULL(p.res_status,'')))) IN ('reservation','provisional','tentative','check in','checked in','checkin')
           OR (@arr < @hotelToday AND LOWER(LTRIM(RTRIM(ISNULL(p.res_status,'')))) IN ('check out','checkout','checked out'))
       )
       AND LTRIM(RTRIM(ISNULL(p.room_no,'')))=@room
       AND COALESCE(TRY_CONVERT(date,NULLIF(p.ArrivalDate,''),23),TRY_CONVERT(date,NULLIF(p.ArrivalDate,''),110),TRY_CONVERT(date,p.ArrivalDate))<@dep
       AND @arr<COALESCE(
            CASE WHEN LOWER(LTRIM(RTRIM(ISNULL(p.res_status,'')))) IN ('check out','checkout','checked out')
                THEN TRY_CONVERT(date,p.actual_checkout_date) END,
            TRY_CONVERT(date,NULLIF(p.DepartureDate,''),23),TRY_CONVERT(date,NULLIF(p.DepartureDate,''),110),TRY_CONVERT(date,p.DepartureDate))
   )
) THEN 1 ELSE 0 END;";
        await using var cmd = new SqlCommand(sql, cn, tx);
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@category", SqlDbType.VarChar, 180).Value = categoryName;
        cmd.Parameters.Add("@room", SqlDbType.VarChar, 100).Value = roomNo;
        cmd.Parameters.Add("@arr", SqlDbType.Date).Value = arrival.Date;
        cmd.Parameters.Add("@hotelToday", SqlDbType.Date).Value = _hotelClock.GetHotelToday(hotelId);
        cmd.Parameters.Add("@dep", SqlDbType.Date).Value = departure.Date;
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) == 1;
    }

    private async Task<List<string>> GetAvailableRoomsAsync(
        SqlConnection cn, SqlTransaction tx, string hotelId, string categoryName,
        DateTime arrival, DateTime departure, int needed, IReadOnlySet<string> excluded, CancellationToken ct, string? councilUserId)
    {
        var sql = @"
;WITH cand AS
(
 SELECT DISTINCT LTRIM(RTRIM(rt.room_no)) AS room_no
 FROM dbo.RoomsTB rt
 LEFT JOIN dbo.RoomBlocksTB rb
   ON rb.HotelID=rt.Hotel_id AND LTRIM(RTRIM(rb.RoomNo))=LTRIM(RTRIM(rt.room_no))
  AND rb.IsActive=1 AND CAST(rb.BlockStartDate AS date)<@dep
  AND @arr<DATEADD(day,1,CAST(ISNULL(rb.BlockEndDate,'9999-12-31') AS date))
 WHERE CONVERT(varchar(50),rt.Hotel_id)=@hotel
   AND LTRIM(RTRIM(ISNULL(rt.room_category,'')))=@category
   AND rb.BlockID IS NULL
)
SELECT TOP (@need) c.room_no
FROM cand c
WHERE NOT EXISTS
(
 SELECT 1 FROM dbo.payments p
 WHERE CONVERT(varchar(50),p.hotel_id)=@hotel
   AND LTRIM(RTRIM(ISNULL(p.descr,'')))='Room Rent'
   AND
       (
           LOWER(LTRIM(RTRIM(ISNULL(p.res_status,'')))) IN ('reservation','provisional','tentative','check in','checked in','checkin')
           OR (@arr < @hotelToday AND LOWER(LTRIM(RTRIM(ISNULL(p.res_status,'')))) IN ('check out','checkout','checked out'))
       )
   AND ISNULL(p.room_no,'') NOT IN ('','UNASSIGNED','Unassigned')
   AND LTRIM(RTRIM(p.room_no))=LTRIM(RTRIM(c.room_no))
   AND COALESCE(TRY_CONVERT(date,NULLIF(p.ArrivalDate,''),23),TRY_CONVERT(date,NULLIF(p.ArrivalDate,''),110),TRY_CONVERT(date,p.ArrivalDate))<@dep
   AND @arr<COALESCE(
            CASE WHEN LOWER(LTRIM(RTRIM(ISNULL(p.res_status,'')))) IN ('check out','checkout','checked out')
                THEN TRY_CONVERT(date,p.actual_checkout_date) END,
            TRY_CONVERT(date,NULLIF(p.DepartureDate,''),23),TRY_CONVERT(date,NULLIF(p.DepartureDate,''),110),TRY_CONVERT(date,p.DepartureDate))
)
ORDER BY TRY_CONVERT(int,c.room_no),c.room_no;";
        if (councilUserId != null)
            sql = sql.Replace("AND rb.BlockID IS NULL", @"AND rb.BlockID IS NULL
   AND UPPER(LTRIM(RTRIM(ISNULL(rt.room_no,''))))<>'UNASSIGNED'
   AND EXISTS (SELECT 1 FROM dbo.UserRoomAccess ura WHERE ura.HotelId=rt.Hotel_id
               AND ura.RoomNo=rt.room_no AND CONVERT(varchar(100),ura.UserId)=@councilUser)");
        var list = new List<string>();
        await using var cmd = new SqlCommand(sql, cn, tx);
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@category", SqlDbType.VarChar, 180).Value = categoryName;
        cmd.Parameters.Add("@arr", SqlDbType.Date).Value = arrival.Date;
        cmd.Parameters.Add("@hotelToday", SqlDbType.Date).Value = _hotelClock.GetHotelToday(hotelId);
        cmd.Parameters.Add("@dep", SqlDbType.Date).Value = departure.Date;
        if (councilUserId != null) cmd.Parameters.Add("@councilUser", SqlDbType.VarChar, 100).Value = councilUserId;
        cmd.Parameters.Add("@need", SqlDbType.Int).Value = Math.Max(1, needed + (excluded?.Count ?? 0));
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct))
        {
            var value = Convert.ToString(rd["room_no"])?.Trim() ?? string.Empty;
            if (value.Length > 0 && (excluded == null || !excluded.Contains(value)))
            {
                list.Add(value);
                if (list.Count >= needed) break;
            }
        }
        return list;
    }

    private async Task<ReservationSettings> LoadReservationSettingsAsync(
        SqlConnection cn, string hotelId, string userId, CancellationToken ct)
    {
        var settings = new ReservationSettings();
        try
        {
            await using var cmd = new SqlCommand(@"
SELECT TOP (1) ISNULL(monthwise,0) AS monthwise
FROM dbo.HotelsSignUpTB WHERE CONVERT(varchar(50),hotel_id)=@hotel;
SELECT TOP (1) vat,gst,bedtax,ISNULL(isincludeinrate,0) AS isincludeinrate
FROM dbo.taxes WHERE CONVERT(varchar(50),hotel_id)=@hotel;", cn);
            cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            if (await rd.ReadAsync(ct)) settings.IsMonthWise = SafeBool(rd["monthwise"]);
            if (await rd.NextResultAsync(ct) && await rd.ReadAsync(ct))
            {
                // Reservation.aspx treats a non-empty VAT field as a VAT property.
                // The Create Reservation room row exposes each configured tax as its own
                // optional checkbox, including a configured 0% Bed Tax.
                var vatText = rd["vat"] == DBNull.Value
                    ? string.Empty
                    : (Convert.ToString(rd["vat"], CultureInfo.InvariantCulture)?.Trim() ?? string.Empty);
                var gstText = rd["gst"] == DBNull.Value
                    ? string.Empty
                    : (Convert.ToString(rd["gst"], CultureInfo.InvariantCulture)?.Trim() ?? string.Empty);
                var bedTaxText = rd["bedtax"] == DBNull.Value
                    ? string.Empty
                    : (Convert.ToString(rd["bedtax"], CultureInfo.InvariantCulture)?.Trim() ?? string.Empty);

                settings.IsVatProperty = vatText.Length > 0;
                settings.TaxLabel = settings.IsVatProperty ? "VAT" : "GST";
                settings.GstPercent = settings.IsVatProperty ? SafeDecimal(rd["vat"]) : SafeDecimal(rd["gst"]);
                settings.BedTaxPercent = SafeDecimal(rd["bedtax"]);
                settings.HasPrimaryTaxConfigured = settings.IsVatProperty ? vatText.Length > 0 : gstText.Length > 0;
                settings.HasBedTaxConfigured = bedTaxText.Length > 0;
                settings.TaxSelectionEnabled = SafeBool(rd["isincludeinrate"]);
            }
        }
        catch (SqlException ex)
        {
            _logger.LogDebug(ex, "Reservation property/tax settings lookup failed.");
        }

        var permission = await LoadReservationPermissionsAsync(cn, hotelId, userId, ct);
        settings.HasDiscount = permission.HasAny("discountblock", "idDiscount", "Discount", "discount");
        settings.HasGst = permission.HasAny("gsttaxblock", "GST", "VAT", "gst");
        settings.HasBedTax = permission.HasAny("bedtaxblock", "BedTax", "bedtax");
        settings.HasProvisional = permission.HasAny("divprovisional", "ProvisionalReservation", "Provisional");
        settings.HasRoomShuffle = permission.HasAny("roomShuffleBlock", "RoomShuffle");
        settings.HasReservationType = permission.HasAny("reservationTypeBlock", "ReservationType");

        // Only the four non-tax Create Reservation actions use the new staff policy.
        // Hotel accounts and main accounts keep the legacy settings above. GST/VAT
        // and Bed Tax continue to use the original lookup for every account.
        var staffActions = await LoadStaffReservationActionsAsync(cn, hotelId, userId, ct);
        if (staffActions != null)
        {
            settings.HasDiscount = staffActions.TryGetValue("discountblock", out var discount) && discount;
            settings.HasProvisional = staffActions.TryGetValue("divprovisional", out var provisional) && provisional;
            settings.HasRoomShuffle = staffActions.TryGetValue("roomShuffleBlock", out var shuffle) && shuffle;
            settings.HasReservationType = staffActions.TryGetValue("ReservationMode", out var mode) && mode;
        }
        return settings;
    }

    // Null means a confirmed legacy hotel/main account; an empty dictionary means
    // deny all four actions. Do not use the selected hotel as the account's origin.
    private async Task<Dictionary<string, bool>?> LoadStaffReservationActionsAsync(
        SqlConnection cn, string hotelId, string userId, CancellationToken ct)
    {
        var actions = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(hotelId) || string.IsNullOrWhiteSpace(userId)) return actions;
        try
        {
            await using (var account = new SqlCommand(@"
SELECT TOP (1) CONVERT(varchar(100),hotel_id), LOWER(LTRIM(RTRIM(ISNULL(role,''))))
FROM dbo.Hms_accounts
WHERE CONVERT(varchar(100),user_id)=@user
ORDER BY CASE WHEN CONVERT(varchar(100),hotel_id)='-1' THEN 0
              WHEN CONVERT(varchar(100),hotel_id)=@hotel THEN 1 ELSE 2 END;", cn))
            {
                account.Parameters.Add("@user", SqlDbType.VarChar, 100).Value = userId;
                account.Parameters.Add("@hotel", SqlDbType.VarChar, 100).Value = hotelId;
                await using var rd = await account.ExecuteReaderAsync(ct);
                if (!await rd.ReadAsync(ct)) return actions;
                if (Convert.ToString(rd.GetValue(0)) == "-1" || Convert.ToString(rd.GetValue(1)) == "hotel")
                    return null;
            }

            // Menu 821 is ExtendedReservation / New Reservation in PageActionsTB.
            // No hotel-wide or -1 permission fallback for a hotel-created user.
            await using var cmd = new SqlCommand(@"
SELECT pa.action_name, ISNULL(p.is_allowed,0) AS allowed
FROM dbo.PageActionsTB pa
OUTER APPLY
(
 SELECT TOP (1) u.is_allowed
 FROM dbo.UserActionPermissionsTB u
 WHERE u.menuid=pa.menuid AND u.action_id=pa.action_id
   AND CONVERT(varchar(100),u.user_id)=@user
   AND CONVERT(varchar(100),u.hotel_id)=@hotel
   AND LOWER(LTRIM(RTRIM(ISNULL(u.permission_for,''))))<>'hotel'
   AND ISNULL(u.is_active,0)=1
 ORDER BY ISNULL(u.updated_date,u.created_date) DESC, u.permission_id DESC
) p
WHERE pa.menuid=821 AND ISNULL(pa.is_active,0)=1;", cn);
            cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 100).Value = hotelId;
            cmd.Parameters.Add("@user", SqlDbType.VarChar, 100).Value = userId;
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var name = Convert.ToString(reader.GetValue(0))?.Trim() ?? string.Empty;
                if (name.Length == 0) continue;
                var allowed = SafeBool(reader.GetValue(1));
                actions[name] = allowed && (!actions.TryGetValue(name, out var prior) || prior);
            }
            return actions;
        }
        catch (SqlException ex)
        {
            _logger.LogWarning(ex, "Create Reservation staff permissions could not be loaded; restricted actions denied.");
            return new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private async Task<PermissionState> LoadReservationPermissionsAsync(
        SqlConnection cn, string hotelId, string userId, CancellationToken ct)
    {
        var menuId = 0;
        try
        {
            await using var menu = new SqlCommand(@"
SELECT TOP (1) menu_id
FROM dbo.AddMenuTB
WHERE ISNULL([show],1)=1
  AND LOWER(REPLACE(REPLACE(REPLACE(ISNULL(page_name,''),'.aspx',''),' ',''),'-',''))
      IN ('reservation','extendedreservation','newreservation','createreservation')
ORDER BY CASE
           WHEN LOWER(LTRIM(RTRIM(ISNULL(page_name,''))))='reservation.aspx' THEN 0
           WHEN LOWER(LTRIM(RTRIM(ISNULL(page_name,''))))='extendedreservation.aspx' THEN 1
           ELSE 2
         END,menu_id;", cn);
            var value = await menu.ExecuteScalarAsync(ct);
            if (value != null && value != DBNull.Value) menuId = Convert.ToInt32(value, CultureInfo.InvariantCulture);
        }
        catch (SqlException ex)
        {
            _logger.LogDebug(ex, "New-reservation menu permission mapping is unavailable.");
        }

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
 WHERE uap.action_id=pa.action_id
   AND uap.menuid=pa.menuid
   AND ISNULL(uap.is_active,0)=1
   AND
   (
       (CONVERT(varchar(50),uap.hotel_id)=@hotel
        AND LOWER(LTRIM(RTRIM(ISNULL(uap.permission_for,''))))='hotel')
       OR
       (CONVERT(varchar(50),uap.user_id)=@user
        AND CONVERT(varchar(50),uap.hotel_id) IN (@hotel,'-1'))
   )
 ORDER BY
   CASE
     WHEN CONVERT(varchar(50),uap.hotel_id)=@hotel
          AND CONVERT(varchar(50),uap.user_id)=@user
          AND LOWER(LTRIM(RTRIM(ISNULL(uap.permission_for,''))))<>'hotel' THEN 0
     WHEN CONVERT(varchar(50),uap.hotel_id)=@hotel
          AND LOWER(LTRIM(RTRIM(ISNULL(uap.permission_for,''))))='hotel' THEN 1
     WHEN CONVERT(varchar(50),uap.hotel_id)=@hotel
          AND CONVERT(varchar(50),uap.user_id)=@user THEN 2
     WHEN CONVERT(varchar(50),uap.hotel_id)='-1'
          AND CONVERT(varchar(50),uap.user_id)=@user THEN 3
     ELSE 4
   END,
   ISNULL(uap.updated_date,uap.created_date) DESC,
   uap.permission_id DESC
) resolved
WHERE pa.menuid=@menuid
  AND ISNULL(pa.is_active,0)=1
ORDER BY pa.action_name;", cn);
            cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            cmd.Parameters.Add("@user", SqlDbType.VarChar, 50).Value = userId;
            cmd.Parameters.Add("@menuid", SqlDbType.Int).Value = menuId;
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            while (await rd.ReadAsync(ct))
            {
                var action = Convert.ToString(rd["action_name"])?.Trim() ?? string.Empty;
                if (action.Length == 0) continue;
                state.All.Add(action);
                if (SafeBool(rd["is_allowed"])) state.Allowed.Add(action);
            }
        }
        catch (SqlException ex)
        {
            _logger.LogDebug(ex, "New-reservation action permissions could not be loaded.");
        }
        return state;
    }

    private static async Task<IReadOnlyList<LookupOption>> LoadRoomCategoriesAsync(
        SqlConnection cn, string hotelId, CancellationToken ct)
    {
        var list = new List<LookupOption>();
        const string sql = @"
SELECT description, localcategoryid
FROM dbo.create_room
WHERE CONVERT(varchar(50),hotel_id)=@hotel
  AND category='Room Rent'
  AND NULLIF(LTRIM(RTRIM(ISNULL(description,''))),'') IS NOT NULL
  AND NULLIF(LTRIM(RTRIM(ISNULL(CONVERT(varchar(100),localcategoryid),''))),'') IS NOT NULL
ORDER BY description;";

        await using var cmd = new SqlCommand(sql, cn);
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct))
        {
            var text = Convert.ToString(rd["description"])?.Trim() ?? string.Empty;
            var value = Convert.ToString(rd["localcategoryid"])?.Trim() ?? string.Empty;
            if (text.Length > 0 && value.Length > 0)
                list.Add(new LookupOption { Value = value, Text = text });
        }
        return list;
    }

    private static async Task<List<(string LocalId, string ExternalId, string Name)>> LoadCategoryIdentitiesAsync(
        SqlConnection cn, SqlTransaction? tx, string hotelId, CancellationToken ct)
    {
        const string sql = @"
SELECT CONVERT(varchar(100),localcategoryid), CONVERT(varchar(100),category_id), description
FROM dbo.create_room
WHERE CONVERT(varchar(50),hotel_id)=@hotel AND category='Room Rent'
ORDER BY description;";
        var list = new List<(string LocalId, string ExternalId, string Name)>();
        await using var cmd = new SqlCommand(sql, cn, tx);
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct))
        {
            var name = (Convert.ToString(rd.GetValue(2)) ?? string.Empty).Trim();
            if (name.Length == 0) continue;
            list.Add(((Convert.ToString(rd.GetValue(0)) ?? string.Empty).Trim(),
                (Convert.ToString(rd.GetValue(1)) ?? string.Empty).Trim(), name));
        }
        return list;
    }

    private static async Task<string> ResolveCategoryNameAsync(
        SqlConnection cn, SqlTransaction? tx, string hotelId, string categoryId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(categoryId) || categoryId.Trim() == "*") return string.Empty;
        var identities = await LoadCategoryIdentitiesAsync(cn, tx, hotelId, ct);
        // The actual selector uses localcategoryid; resolve it before checking legacy
        // external IDs or names, rather than an unordered SQL TOP (1) across all keys.
        foreach (var matches in new[] {
            identities.Where(x => SameCategoryKey(x.LocalId, categoryId)),
            identities.Where(x => SameCategoryKey(x.ExternalId, categoryId)),
            identities.Where(x => SameCategoryKey(x.Name, categoryId)) })
        {
            var names = matches.Select(x => x.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (names.Count > 0) return names.Count == 1 ? names[0] : string.Empty;
        }
        return string.Empty;
    }

    private static async Task<RoomOccupancyLimitsResult> GetOccupancyLimitsAsync(
        SqlConnection cn, SqlTransaction? tx, string hotelId, string categoryId, CancellationToken ct)
    {
        var result = new RoomOccupancyLimitsResult();
        const string sql = @"
SELECT TOP (1) ISNULL(Adult_Spaces,0),ISNULL(Children_Spaces,0),ISNULL(Cot_Spaces,0)
FROM dbo.create_room
WHERE CONVERT(varchar(50),hotel_id)=@hotel AND CONVERT(varchar(100),localcategoryid)=@category;";
        await using var cmd = new SqlCommand(sql, cn, tx);
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@category", SqlDbType.VarChar, 100).Value = categoryId;
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        if (await rd.ReadAsync(ct))
        {
            result.Adults = Math.Max(0, SafeInt(rd.GetValue(0)));
            result.Children = Math.Max(0, SafeInt(rd.GetValue(1)));
            result.Infants = Math.Max(0, SafeInt(rd.GetValue(2)));
        }
        return result;
    }

    private static int CalculateMonthCount(DateTime arrival, DateTime departure)
    {
        if (departure <= arrival) return 0;
        var months = (departure.Year - arrival.Year) * 12 + departure.Month - arrival.Month;
        if (months == 0) return 1;
        if (departure.Day == arrival.Day) return months;
        if (months == 1 && departure.Day < arrival.Day) return 1;
        if (departure.Day > arrival.Day) return months + 1;
        return months;
    }

    private static CreateReservationQuoteResult FailQuote(string message)
        => new() { Success = false, Message = message };

    private sealed record CreationEmailSettings(string FromEmail, string FromName,
        string Host, int Port, bool UseSsl, string SmtpUser, string Password);

    private sealed record CreationSmtpLookup(CreationEmailSettings? Settings, string FailureReason);

    /// <summary>
    /// WebForms EmailSender.GetActiveConfig uses hotel SMTP first and hotel_id = -1
    /// as the global fallback. Check every active candidate: a broken hotel-specific
    /// record must not prevent a valid global setting being used.
    /// The DPAPI password can ONLY be decrypted on the Windows server whose
    /// LocalMachine key protected the password (or with correctly migrated keys).
    /// </summary>
    private async Task<CreationSmtpLookup> LoadCreationSmtpAsync(
        SqlConnection cn, string hotelId, CancellationToken ct)
    {
        const string sql = @"
SELECT FromEmail,FromName,SmtpHost,SmtpPort,UseSsl,SmtpUser,SmtpPassEnc
FROM dbo.EmailSettingsTB
WHERE IsActive=1 AND CONVERT(varchar(50),hotel_id) IN (@hotel,'-1')
ORDER BY CASE WHEN CONVERT(varchar(50),hotel_id)=@hotel THEN 0 ELSE 1 END, ID DESC;";

        await using var cmd = new SqlCommand(sql, cn);
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        var found = false;
        var reason = "No active SMTP settings found for this hotel or global fallback.";
        while (await rd.ReadAsync(ct))
        {
            found = true;
            var from = Convert.ToString(rd["FromEmail"])?.Trim() ?? string.Empty;
            var name = Convert.ToString(rd["FromName"])?.Trim() ?? string.Empty;
            var host = Convert.ToString(rd["SmtpHost"])?.Trim() ?? string.Empty;
            var port = SafeInt(rd["SmtpPort"]);
            var ssl = SafeBool(rd["UseSsl"]);
            var user = Convert.ToString(rd["SmtpUser"])?.Trim() ?? string.Empty;
            var encrypted = Convert.ToString(rd["SmtpPassEnc"])?.Trim() ?? string.Empty;

            if (!IsValidEmail(from) || host.Length == 0 || port is <= 0 or > 65535)
            {
                reason = "SMTP settings are incomplete (sender, host or port).";
                _logger.LogWarning("Hotel {HotelId}: an active SMTP record is incomplete; trying fallback if present.", hotelId);
                continue;
            }

            string password;
            try
            {
                password = DecryptEmailPassword(encrypted);
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException or PlatformNotSupportedException)
            {
                reason = "SMTP password cannot be decrypted on this server. Re-save/re-encrypt the SMTP password on the MVC Windows server.";
                _logger.LogWarning(ex, "Hotel {HotelId}: SMTP DPAPI password cannot be decrypted on this server; trying global fallback.", hotelId);
                continue;
            }

            if (user.Length > 0 && password.Length == 0)
            {
                reason = "SMTP username is configured but password is empty.";
                _logger.LogWarning("Hotel {HotelId}: SMTP password is empty; trying global fallback.", hotelId);
                continue;
            }
            return new CreationSmtpLookup(
                new CreationEmailSettings(from, name, host, port, ssl, user, password),
                string.Empty);
        }
        return new CreationSmtpLookup(null, found ? reason :
            "No active SMTP settings found for this hotel or global fallback.");
    }

    private async Task<(string Guest, string Hotel)> SendCreationNotificationsAsync(
        string hotelId, string suppliedHotelName, string regId,
        CreateReservationRequest request, IReadOnlyList<ValidatedRoom> rooms, decimal total)
    {
        // Always save the booking first. Email failures are independent of the
        // reservation transaction and must not make a saved booking look failed.
        string guestEmail = request.Email ?? string.Empty;
        string guestPhone = request.Phone ?? string.Empty;
        string hotelEmail = string.Empty;
        string hotelName = string.IsNullOrWhiteSpace(suppliedHotelName) ? "Hotel" : suppliedHotelName;
        string currency = "GBP";
        CreationEmailSettings? settings = null;
        string? lookupFailure = null;
        try
        {
            await using var cn = new SqlConnection(_connectionString);
            await cn.OpenAsync(CancellationToken.None);

            // Hotel metadata is optional for SMTP lookup: a missing/renamed hotel
            // metadata column must never be misreported as missing SMTP settings.
            try
            {
                await using var hotel = new SqlCommand(@"
SELECT TOP (1) name,email,currency FROM dbo.HotelsSignUpTB
WHERE CONVERT(varchar(50),hotel_id)=@hotel;", cn);
                hotel.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                await using var rd = await hotel.ExecuteReaderAsync(CancellationToken.None);
                if (await rd.ReadAsync(CancellationToken.None))
                {
                    hotelName = Convert.ToString(rd["name"])?.Trim() is { Length: > 0 } n ? n : hotelName;
                    hotelEmail = Convert.ToString(rd["email"])?.Trim() ?? string.Empty;
                    currency = NormalizeCurrencyCode(Convert.ToString(rd["currency"]));
                }
            }
            catch (SqlException ex)
            {
                _logger.LogWarning(ex, "Reservation {RegId}: hotel notification metadata lookup failed; SMTP settings will still be checked.", regId);
                // Recover the hotel recipient even if optional currency is missing.
                try
                {
                    await using var fallback = new SqlCommand(@"
SELECT TOP (1) name,email FROM dbo.HotelsSignUpTB
WHERE CONVERT(varchar(50),hotel_id)=@hotel;", cn);
                    fallback.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                    await using var r = await fallback.ExecuteReaderAsync(CancellationToken.None);
                    if (await r.ReadAsync(CancellationToken.None))
                    {
                        hotelName = Convert.ToString(r["name"])?.Trim() is { Length: > 0 } n ? n : hotelName;
                        hotelEmail = Convert.ToString(r["email"])?.Trim() ?? string.Empty;
                    }
                }
                catch (SqlException nested)
                {
                    _logger.LogWarning(nested, "Reservation {RegId}: fallback hotel email lookup failed.", regId);
                }
            }

            var smtp = await LoadCreationSmtpAsync(cn, hotelId, CancellationToken.None);
            settings = smtp.Settings;
            lookupFailure = smtp.FailureReason;
        }
        catch (SqlException ex)
        {
            lookupFailure = "SMTP database query failed. Check the server logs and EmailSettingsTB schema.";
            _logger.LogError(ex, "Reservation {RegId}: SQL error loading SMTP settings for hotel {HotelId}.", regId, hotelId);
        }
        catch (Exception ex)
        {
            lookupFailure = "SMTP configuration could not be read; check server logs.";
            _logger.LogError(ex, "Reservation {RegId}: unexpected error loading SMTP settings for hotel {HotelId}.", regId, hotelId);
        }

        if (settings is null)
        {
            var reason = lookupFailure ?? "No usable SMTP configuration was found.";
            _logger.LogWarning("Reservation {RegId}: notifications not sent: {Reason}", regId, reason);
            await RecordCreationEmailFailuresAsync(hotelId, regId, guestEmail, hotelEmail, reason);
            return (string.IsNullOrWhiteSpace(guestEmail) ? "Skipped (recipient email missing)" : $"Failed ({reason})", $"Failed ({reason})");
        }

        var guestName = (request.FirstName + " " + request.LastName).Trim();
        var stayDates = $"{request.ArrivalDate:dd MMM yyyy} – {request.DepartureDate:dd MMM yyyy}";

        // Guest email contains only room type, rate plan and stay dates.
        // Never pass assigned room numbers to the guest email builder.
        static string Cell(string value) =>
            "<td style='padding:15px 10px;border-bottom:1px solid #e2eaf0;" +
            "font:12px/18px Arial,Helvetica,sans-serif;color:#233e52;" +
            "vertical-align:top;word-break:break-word'>" + EscapeEmailHtml(value) + "</td>";
        var guestRoomRows = string.Join("", rooms.Select(r =>
            BuildGuestReservationRoomRow(r.CategoryName, r.PlanName, r.ArrivalDate, r.DepartureDate)));
        var hotelRoomRows = string.Join("", rooms.Select(r =>
            "<tr>" + Cell(r.CategoryName) + Cell(r.PlanName) +
            Cell(string.Join(", ", r.AssignedRooms)) +
            Cell($"{r.ArrivalDate:dd MMM yyyy} – {r.DepartureDate:dd MMM yyyy}") + "</tr>"));

        var guestSubject = request.IsProvisional
            ? $"Provisional reservation at {hotelName} – {regId}"
            : $"Your booking is confirmed at {hotelName} – {regId}";
        var hotelSubject = $"New {(request.IsProvisional ? "Provisional " : "")}Reservation - {guestName} - {regId}";

        // Both HTML bodies are generated in the service, exactly as in the legacy
        // flow. SMTP notifications remain independent after reservation commit.
        var guestHtml = BuildGuestReservationHtml(
            hotelName, guestName, regId, stayDates, currency, total,
            guestRoomRows, request.IsProvisional);
        var hotelHtml = BuildHotelReservationHtml(
            hotelName, guestName, guestEmail, guestPhone, regId,
            stayDates, currency, total, hotelRoomRows, request.IsProvisional);
        var guestTask = SendCreationEmailAsync(hotelId, regId, "BOOKING_GUEST",
            guestEmail, guestSubject, guestHtml, settings);
        var hotelTask = SendCreationEmailAsync(hotelId, regId, "BOOKING_HOTEL",
            hotelEmail, hotelSubject, hotelHtml, settings);
        await Task.WhenAll(guestTask, hotelTask);
        return (await guestTask, await hotelTask);
    }

    // Values are encoded before insertion into built-in HTML. Encode braces too so
    // untrusted hotel/guest values cannot be mistaken for later HTML placeholders.
    private static string EscapeEmailHtml(string? value) =>
        WebUtility.HtmlEncode(value ?? string.Empty)
            .Replace("{", "&#123;", StringComparison.Ordinal)
            .Replace("}", "&#125;", StringComparison.Ordinal);

    internal static string BuildGuestReservationRoomRow(string category, string plan, DateTime arrival, DateTime departure)
    {
        static string Cell(string value) =>
            "<td style='padding:15px 10px;border-bottom:1px solid #e2eaf0;" +
            "font:12px/18px Arial,Helvetica,sans-serif;color:#233e52;" +
            "vertical-align:top;word-break:break-word'>" + EscapeEmailHtml(value) + "</td>";
        return "<tr>" + Cell(category) + Cell(plan) +
            Cell($"{arrival:dd MMM yyyy} – {departure:dd MMM yyyy}") + "</tr>";
    }

    // Guest confirmation deliberately has NO room number column or assignment data.
    // HTML is embedded in this service; there is no disk template or renderer.
    private const string DefaultConfirmationBody = "Your reservation is confirmed. We look forward to welcoming you. Your booking details are shown below.";

    internal static string BuildGuestConfirmationMessage(string guestName) =>
        $"Hello {guestName},\n\n{DefaultConfirmationBody}";

    private static string BuildGuestConfirmationMessageHtml(string guestName, string? message)
    {
        var text = (message ?? BuildGuestConfirmationMessage(guestName))
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace("\r", "\n", StringComparison.Ordinal).Trim();
        static string EncodeLines(string value) => EscapeEmailHtml(value)
            .Replace("\n", "<br>", StringComparison.Ordinal);

        // Preserve the standard greeting style when the message starts with a
        // separate, single-line greeting. The remaining text is editable prose.
        var paragraphBreak = text.IndexOf("\n\n", StringComparison.Ordinal);
        if (paragraphBreak > 0 && !text[..paragraphBreak].Contains('\n'))
        {
            return $"<p style=\"margin:0 0 7px;font-size:16px;font-weight:700;color:#142638\">{EncodeLines(text[..paragraphBreak])}</p>\n" +
                   $"<p style=\"margin:0 0 25px;font:14px/23px Arial,Helvetica,sans-serif;color:#617386\">{EncodeLines(text[(paragraphBreak + 2)..])}</p>";
        }
        return $"<p style=\"margin:0 0 25px;font:14px/23px Arial,Helvetica,sans-serif;color:#617386\">{EncodeLines(text)}</p>";
    }

    internal static string BuildGuestReservationHtml(
        string hotelName, string guestName, string regId, string stayDates,
        string currency, decimal total, string guestRoomRows, bool provisional, string? confirmationMessage = null)
    {
        const string confirmedHtml = """
        <!doctype html>
        <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"><meta name="x-apple-disable-message-reformatting"><title>BOOKING CONFIRMED — {{HotelName}}</title>
        <style>
          @media screen and (max-width:620px) {
            .email-wrap { width:100%!important; }
            .email-pad { padding-left:22px!important; padding-right:22px!important; }
            .mobile-block { display:block!important;width:100%!important;padding-right:0!important;box-sizing:border-box!important;padding-bottom:9px!important; }
            .mobile-title {font-size:26px!important;line-height:33px!important;}
            .outer-pad {padding:0!important;}
            .small-table th,.small-table td {font-size:11px!important;padding:10px 5px!important;}
          }
        </style></head>
        <body style="margin:0;padding:0;background:#EEF3F6;font-family:Arial,Helvetica,sans-serif;color:#142638;-webkit-text-size-adjust:100%;">
        <div style="display:none!important;font-size:1px;color:#f0f4f7;line-height:1px;opacity:0;max-height:0;max-width:0;overflow:hidden;mso-hide:all">Your booking at {{HotelName}} is confirmed — {{ReservationId}}.</div>
        <table role="presentation" border="0" cellpadding="0" cellspacing="0" width="100%" style="background:#EEF3F6;border-collapse:collapse;"><tr><td class="outer-pad" style="padding:38px 14px 52px;" align="center">
        <table role="presentation" border="0" cellpadding="0" cellspacing="0" width="600" class="email-wrap" style="width:600px;max-width:600px;background:#fff;border-collapse:separate;border-spacing:0;border-radius:18px;overflow:hidden;box-shadow:0 12px 34px rgba(23,49,70,.07);text-align:left;">
        <tr><td style="height:5px;background:#2FAA8F;font-size:0;line-height:5px">&nbsp;</td></tr>
        <tr><td class="email-pad" style="background:#10273E;padding:28px 35px 35px;">
        <table width="100%" cellpadding="0" cellspacing="0" role="presentation"><tr><td style="vertical-align:middle"><p style="margin:0;color:white;font-size:20px;line-height:26px;font-family:Arial,Helvetica,sans-serif;font-weight:800;letter-spacing:-.4px">{{HotelName}}</p></td><td align="right" style="vertical-align:middle;color:#9DB8C8;font-family:Arial,Helvetica,sans-serif;font-size:10px;font-weight:700;letter-spacing:1.2px;white-space:nowrap">ORA PMS</td></tr></table>
        <div style="height:1px;background:#2E465B;margin:22px 0 27px"></div>
        <p style="margin:0 0 9px;color:#7DDBBE;letter-spacing:1.8px;font-weight:800;font-size:11px;line-height:16px;text-transform:uppercase">BOOKING CONFIRMED</p>
        <h1 class="mobile-title" style="margin:0;color:#fff;font-family:Arial,Helvetica,sans-serif;font-size:30px;line-height:39px;letter-spacing:-.8px;font-weight:800">Your stay is booked.</h1>
        <p style="margin:12px 0 0;color:#C7D7E2;font-size:14px;line-height:22px">Your reservation is confirmed and your stay details are below.</p>
        </td></tr>
        <tr><td class="email-pad" style="padding:30px 35px 35px;background:#fff;">
        {{ConfirmationMessage}}
        
        <div style="border-radius:12px;padding:18px 20px;background:#F4F8FA;border:1px solid #E2EAF0;margin:0 0 25px">
        <table width="100%" cellpadding="0" cellspacing="0" role="presentation"><tr><td style="vertical-align:middle"><span style="font-size:11px;letter-spacing:.9px;color:#617386;text-transform:uppercase;font-weight:700">Booking reference</span><br><strong style="display:inline-block;margin-top:5px;font-size:19px;letter-spacing:.2px;color:#142638">{{ReservationId}}</strong></td><td style="text-align:right;vertical-align:middle"><span style="display:inline-block;border-radius:20px;padding:7px 13px;background:#E8F6F0;color:#0C8462;font-size:11px;font-family:Arial,Helvetica,sans-serif;letter-spacing:.85px;font-weight:800;text-transform:uppercase;">Confirmed</span></td></tr></table></div>
        <table role="presentation" cellpadding="0" cellspacing="0" width="100%" style="width:100%;border-collapse:collapse;"><tr><td class="mobile-block" width="50%" style="width:50%;vertical-align:top;padding:0 5px 0 0"><div style="background:#F4F8FA;border-radius:12px;padding:17px 18px;min-height:67px;"><div style="font-family:Arial,Helvetica,sans-serif;font-size:11px;line-height:16px;font-weight:700;letter-spacing:1.1px;text-transform:uppercase;color:#60768b;">Your stay</div><div style="margin-top:7px;font-family:Arial,Helvetica,sans-serif;font-size:16px;line-height:24px;font-weight:700;color:#122e45;">{{StayDates}}</div></div></td><td class="mobile-block" width="50%" style="width:50%;vertical-align:top;padding:0 5px 0 0"><div style="background:#F4F8FA;border-radius:12px;padding:17px 18px;min-height:67px;"><div style="font-family:Arial,Helvetica,sans-serif;font-size:11px;line-height:16px;font-weight:700;letter-spacing:1.1px;text-transform:uppercase;color:#60768b;">Total booking amount</div><div style="margin-top:7px;font-family:Arial,Helvetica,sans-serif;font-size:16px;line-height:24px;font-weight:700;color:#122e45;">{{Currency}} {{GrandTotal}}</div></div></td></tr></table>
        
        <div style="height:23px"></div>
        <p style="font-size:11px;font-weight:800;letter-spacing:1.3px;color:#527184;text-transform:uppercase;margin:0 0 12px;">Your room selection</p>
        <table role="presentation" width="100%" cellspacing="0" cellpadding="0" style="border-collapse:collapse;width:100%;border:1px solid #E2EAF0;border-radius:10px;background:#fff;table-layout:fixed;"><thead><tr style="background:#F2F7F9"><th align="left" width="38%" style="font:700 11px Arial,Helvetica,sans-serif;text-transform:uppercase;letter-spacing:.5px;color:#617588;padding:13px 10px;text-align:left;white-space:normal">Room type</th><th align="left" width="32%" style="font:700 11px Arial,Helvetica,sans-serif;text-transform:uppercase;letter-spacing:.5px;color:#617588;padding:13px 10px;text-align:left;white-space:normal">Rate plan</th><th align="left" width="30%" style="font:700 11px Arial,Helvetica,sans-serif;text-transform:uppercase;letter-spacing:.5px;color:#617588;padding:13px 10px;text-align:left;white-space:normal">Stay dates</th></tr></thead><tbody>{{GuestRoomRows}}</tbody></table>
        <p style="margin:18px 0 0;font:12px/20px Arial,Helvetica,sans-serif;color:#617386">Your booking summary shows the room category and rate plan. Room assignment details will be provided by the property when applicable.</p>
        <div style="margin-top:28px;padding-top:19px;border-top:1px solid #E2EAF0"><p style="margin:0;font:13px/21px Arial,Helvetica,sans-serif;color:#617386">Warm regards,<br><strong style="color:#142638">{{HotelName}} Team</strong></p></div>
        </td></tr>
        <tr><td class="email-pad" style="background:#F6F9FB;padding:22px 35px 26px;border-top:1px solid #E7EEF3;">
        <p style="font:12px/19px Arial,Helvetica,sans-serif;color:#627789;margin:0 0 8px">This is an automated email from {{HotelName}}.</p>
        <p style="font:11px/18px Arial,Helvetica,sans-serif;color:#8CA0AE;margin:0">&copy; {{Year}} {{HotelName}} &nbsp;&middot;&nbsp; Powered by ORA PMS</p>
        </td></tr>
        </table>
        </td></tr></table></body></html>
        """;
        const string provisionalHtml = """
        <!doctype html>
        <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"><meta name="x-apple-disable-message-reformatting"><title>PROVISIONAL RESERVATION — {{HotelName}}</title>
        <style>
          @media screen and (max-width:620px) {
            .email-wrap { width:100%!important; }
            .email-pad { padding-left:22px!important; padding-right:22px!important; }
            .mobile-block { display:block!important;width:100%!important;padding-right:0!important;box-sizing:border-box!important;padding-bottom:9px!important; }
            .mobile-title {font-size:26px!important;line-height:33px!important;}
            .outer-pad {padding:0!important;}
            .small-table th,.small-table td {font-size:11px!important;padding:10px 5px!important;}
          }
        </style></head>
        <body style="margin:0;padding:0;background:#EEF3F6;font-family:Arial,Helvetica,sans-serif;color:#142638;-webkit-text-size-adjust:100%;">
        <div style="display:none!important;font-size:1px;color:#f0f4f7;line-height:1px;opacity:0;max-height:0;max-width:0;overflow:hidden;mso-hide:all">Your provisional reservation at {{HotelName}} — {{ReservationId}}.</div>
        <table role="presentation" border="0" cellpadding="0" cellspacing="0" width="100%" style="background:#EEF3F6;border-collapse:collapse;"><tr><td class="outer-pad" style="padding:38px 14px 52px;" align="center">
        <table role="presentation" border="0" cellpadding="0" cellspacing="0" width="600" class="email-wrap" style="width:600px;max-width:600px;background:#fff;border-collapse:separate;border-spacing:0;border-radius:18px;overflow:hidden;box-shadow:0 12px 34px rgba(23,49,70,.07);text-align:left;">
        <tr><td style="height:5px;background:#E4AA55;font-size:0;line-height:5px">&nbsp;</td></tr>
        <tr><td class="email-pad" style="background:#10273E;padding:28px 35px 35px;">
        <table width="100%" cellpadding="0" cellspacing="0" role="presentation"><tr><td style="vertical-align:middle"><p style="margin:0;color:white;font-size:20px;line-height:26px;font-family:Arial,Helvetica,sans-serif;font-weight:800;letter-spacing:-.4px">{{HotelName}}</p></td><td align="right" style="vertical-align:middle;color:#9DB8C8;font-family:Arial,Helvetica,sans-serif;font-size:10px;font-weight:700;letter-spacing:1.2px;white-space:nowrap">ORA PMS</td></tr></table>
        <div style="height:1px;background:#2E465B;margin:22px 0 27px"></div>
        <p style="margin:0 0 9px;color:#7DDBBE;letter-spacing:1.8px;font-weight:800;font-size:11px;line-height:16px;text-transform:uppercase">PROVISIONAL RESERVATION</p>
        <h1 class="mobile-title" style="margin:0;color:#fff;font-family:Arial,Helvetica,sans-serif;font-size:30px;line-height:39px;letter-spacing:-.8px;font-weight:800">We have your request.</h1>
        <p style="margin:12px 0 0;color:#C7D7E2;font-size:14px;line-height:22px">Your reservation has been recorded as provisional.</p>
        </td></tr>
        <tr><td class="email-pad" style="padding:30px 35px 35px;background:#fff;">
        <p style="margin:0 0 7px;font-size:16px;font-weight:700;color:#142638">Hello {{GuestName}},</p>
        <p style="margin:0 0 25px;font:14px/23px Arial,Helvetica,sans-serif;color:#617386">Your provisional reservation has been received. Your reservation is currently provisional. Please refer to your booking arrangements for the next steps.</p>
        
        <div style="border-radius:12px;padding:18px 20px;background:#F4F8FA;border:1px solid #E2EAF0;margin:0 0 25px">
        <table width="100%" cellpadding="0" cellspacing="0" role="presentation"><tr><td style="vertical-align:middle"><span style="font-size:11px;letter-spacing:.9px;color:#617386;text-transform:uppercase;font-weight:700">Booking reference</span><br><strong style="display:inline-block;margin-top:5px;font-size:19px;letter-spacing:.2px;color:#142638">{{ReservationId}}</strong></td><td style="text-align:right;vertical-align:middle"><span style="display:inline-block;border-radius:20px;padding:7px 13px;background:#FFF3DB;color:#9B6714;font-size:11px;font-family:Arial,Helvetica,sans-serif;letter-spacing:.85px;font-weight:800;text-transform:uppercase;">Provisional</span></td></tr></table></div>
        <table role="presentation" cellpadding="0" cellspacing="0" width="100%" style="width:100%;border-collapse:collapse;"><tr><td class="mobile-block" width="50%" style="width:50%;vertical-align:top;padding:0 5px 0 0"><div style="background:#F4F8FA;border-radius:12px;padding:17px 18px;min-height:67px;"><div style="font-family:Arial,Helvetica,sans-serif;font-size:11px;line-height:16px;font-weight:700;letter-spacing:1.1px;text-transform:uppercase;color:#60768b;">Your stay</div><div style="margin-top:7px;font-family:Arial,Helvetica,sans-serif;font-size:16px;line-height:24px;font-weight:700;color:#122e45;">{{StayDates}}</div></div></td><td class="mobile-block" width="50%" style="width:50%;vertical-align:top;padding:0 5px 0 0"><div style="background:#F4F8FA;border-radius:12px;padding:17px 18px;min-height:67px;"><div style="font-family:Arial,Helvetica,sans-serif;font-size:11px;line-height:16px;font-weight:700;letter-spacing:1.1px;text-transform:uppercase;color:#60768b;">Total booking amount</div><div style="margin-top:7px;font-family:Arial,Helvetica,sans-serif;font-size:16px;line-height:24px;font-weight:700;color:#122e45;">{{Currency}} {{GrandTotal}}</div></div></td></tr></table>
        
        <div style="height:23px"></div>
        <p style="font-size:11px;font-weight:800;letter-spacing:1.3px;color:#527184;text-transform:uppercase;margin:0 0 12px;">Your room selection</p>
        <table role="presentation" width="100%" cellspacing="0" cellpadding="0" style="border-collapse:collapse;width:100%;border:1px solid #E2EAF0;border-radius:10px;background:#fff;table-layout:fixed;"><thead><tr style="background:#F2F7F9"><th align="left" width="38%" style="font:700 11px Arial,Helvetica,sans-serif;text-transform:uppercase;letter-spacing:.5px;color:#617588;padding:13px 10px;text-align:left;white-space:normal">Room type</th><th align="left" width="32%" style="font:700 11px Arial,Helvetica,sans-serif;text-transform:uppercase;letter-spacing:.5px;color:#617588;padding:13px 10px;text-align:left;white-space:normal">Rate plan</th><th align="left" width="30%" style="font:700 11px Arial,Helvetica,sans-serif;text-transform:uppercase;letter-spacing:.5px;color:#617588;padding:13px 10px;text-align:left;white-space:normal">Stay dates</th></tr></thead><tbody>{{GuestRoomRows}}</tbody></table>
        <p style="margin:18px 0 0;font:12px/20px Arial,Helvetica,sans-serif;color:#617386">Your booking summary shows the room category and rate plan. Room assignment details will be provided by the property when applicable.</p>
        <div style="margin-top:28px;padding-top:19px;border-top:1px solid #E2EAF0"><p style="margin:0;font:13px/21px Arial,Helvetica,sans-serif;color:#617386">Warm regards,<br><strong style="color:#142638">{{HotelName}} Team</strong></p></div>
        </td></tr>
        <tr><td class="email-pad" style="background:#F6F9FB;padding:22px 35px 26px;border-top:1px solid #E7EEF3;">
        <p style="font:12px/19px Arial,Helvetica,sans-serif;color:#627789;margin:0 0 8px">This is an automated email from {{HotelName}}.</p>
        <p style="font:11px/18px Arial,Helvetica,sans-serif;color:#8CA0AE;margin:0">&copy; {{Year}} {{HotelName}} &nbsp;&middot;&nbsp; Powered by ORA PMS</p>
        </td></tr>
        </table>
        </td></tr></table></body></html>
        """;
        var template = provisional ? provisionalHtml : confirmedHtml;
        // Replace template tokens in one pass; user text is never interpreted as a token.
        return Regex.Replace(template, @"\{\{(HotelName|GuestName|ReservationId|StayDates|Currency|GrandTotal|GuestRoomRows|Year|ConfirmationMessage)\}\}", match => match.Groups[1].Value switch
        {
            "HotelName" => EscapeEmailHtml(hotelName),
            "GuestName" => EscapeEmailHtml(guestName),
            "ReservationId" => EscapeEmailHtml(regId),
            "StayDates" => EscapeEmailHtml(stayDates),
            "Currency" => EscapeEmailHtml(currency),
            "GrandTotal" => total.ToString("0.00", CultureInfo.InvariantCulture),
            "GuestRoomRows" => guestRoomRows,
            "Year" => DateTime.UtcNow.Year.ToString(CultureInfo.InvariantCulture),
            "ConfirmationMessage" => BuildGuestConfirmationMessageHtml(guestName, confirmationMessage),
            _ => match.Value
        });
    }

    // The hotel-facing notification retains assigned room numbers.
    private static string BuildHotelReservationHtml(
        string hotelName, string guestName, string guestEmail, string guestPhone,
        string regId, string stayDates, string currency, decimal total,
        string hotelRoomRows, bool provisional)
    {
        const string confirmedHtml = """
        <!doctype html>
        <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"><meta name="x-apple-disable-message-reformatting"><title>NEW RESERVATION — {{HotelName}}</title>
        <style>
          @media screen and (max-width:620px) {
            .email-wrap { width:100%!important; }
            .email-pad { padding-left:22px!important; padding-right:22px!important; }
            .mobile-block { display:block!important;width:100%!important;padding-right:0!important;box-sizing:border-box!important;padding-bottom:9px!important; }
            .mobile-title {font-size:26px!important;line-height:33px!important;}
            .outer-pad {padding:0!important;}
            .small-table th,.small-table td {font-size:11px!important;padding:10px 5px!important;}
          }
        </style></head>
        <body style="margin:0;padding:0;background:#EEF3F6;font-family:Arial,Helvetica,sans-serif;color:#142638;-webkit-text-size-adjust:100%;">
        <div style="display:none!important;font-size:1px;color:#f0f4f7;line-height:1px;opacity:0;max-height:0;max-width:0;overflow:hidden;mso-hide:all">New reservation from {{GuestName}} — {{ReservationId}}.</div>
        <table role="presentation" border="0" cellpadding="0" cellspacing="0" width="100%" style="background:#EEF3F6;border-collapse:collapse;"><tr><td class="outer-pad" style="padding:38px 14px 52px;" align="center">
        <table role="presentation" border="0" cellpadding="0" cellspacing="0" width="600" class="email-wrap" style="width:600px;max-width:600px;background:#fff;border-collapse:separate;border-spacing:0;border-radius:18px;overflow:hidden;box-shadow:0 12px 34px rgba(23,49,70,.07);text-align:left;">
        <tr><td style="height:5px;background:#2FAA8F;font-size:0;line-height:5px">&nbsp;</td></tr>
        <tr><td class="email-pad" style="background:#10273E;padding:28px 35px 35px;">
        <table width="100%" cellpadding="0" cellspacing="0" role="presentation"><tr><td style="vertical-align:middle"><p style="margin:0;color:white;font-size:20px;line-height:26px;font-family:Arial,Helvetica,sans-serif;font-weight:800;letter-spacing:-.4px">{{HotelName}}</p></td><td align="right" style="vertical-align:middle;color:#9DB8C8;font-family:Arial,Helvetica,sans-serif;font-size:10px;font-weight:700;letter-spacing:1.2px;white-space:nowrap">ORA PMS</td></tr></table>
        <div style="height:1px;background:#2E465B;margin:22px 0 27px"></div>
        <p style="margin:0 0 9px;color:#7DDBBE;letter-spacing:1.8px;font-weight:800;font-size:11px;line-height:16px;text-transform:uppercase">NEW RESERVATION</p>
        <h1 class="mobile-title" style="margin:0;color:#fff;font-family:Arial,Helvetica,sans-serif;font-size:30px;line-height:39px;letter-spacing:-.8px;font-weight:800">A new booking has arrived.</h1>
        <p style="margin:12px 0 0;color:#C7D7E2;font-size:14px;line-height:22px">Reservation activity notification for your front desk.</p>
        </td></tr>
        <tr><td class="email-pad" style="padding:30px 35px 35px;background:#fff;">
        <p style="margin:0 0 23px;font:14px/23px Arial,Helvetica,sans-serif;color:#617386">A new reservation has been recorded. Below is the information available in ORA PMS.</p>
        
        <div style="border-radius:12px;padding:18px 20px;background:#F4F8FA;border:1px solid #E2EAF0;margin:0 0 25px">
        <table width="100%" cellpadding="0" cellspacing="0" role="presentation"><tr><td style="vertical-align:middle"><span style="font-size:11px;letter-spacing:.9px;color:#617386;text-transform:uppercase;font-weight:700">Booking reference</span><br><strong style="display:inline-block;margin-top:5px;font-size:19px;letter-spacing:.2px;color:#142638">{{ReservationId}}</strong></td><td style="text-align:right;vertical-align:middle"><span style="display:inline-block;border-radius:20px;padding:7px 13px;background:#E8F6F0;color:#0C8462;font-size:11px;font-family:Arial,Helvetica,sans-serif;letter-spacing:.85px;font-weight:800;text-transform:uppercase;">Confirmed</span></td></tr></table></div>
        <table role="presentation" cellpadding="0" cellspacing="0" width="100%" style="width:100%;border-collapse:collapse;"><tr><td class="mobile-block" width="50%" style="width:50%;vertical-align:top;padding:0 5px 0 0"><div style="background:#F4F8FA;border-radius:12px;padding:17px 18px;min-height:67px;"><div style="font-family:Arial,Helvetica,sans-serif;font-size:11px;line-height:16px;font-weight:700;letter-spacing:1.1px;text-transform:uppercase;color:#60768b;">Your stay</div><div style="margin-top:7px;font-family:Arial,Helvetica,sans-serif;font-size:16px;line-height:24px;font-weight:700;color:#122e45;">{{StayDates}}</div></div></td><td class="mobile-block" width="50%" style="width:50%;vertical-align:top;padding:0 5px 0 0"><div style="background:#F4F8FA;border-radius:12px;padding:17px 18px;min-height:67px;"><div style="font-family:Arial,Helvetica,sans-serif;font-size:11px;line-height:16px;font-weight:700;letter-spacing:1.1px;text-transform:uppercase;color:#60768b;">Total booking amount</div><div style="margin-top:7px;font-family:Arial,Helvetica,sans-serif;font-size:16px;line-height:24px;font-weight:700;color:#122e45;">{{Currency}} {{GrandTotal}}</div></div></td></tr></table>
        
        <div style="height:25px"></div>
        <p style="font-size:11px;font-weight:800;letter-spacing:1.3px;color:#527184;text-transform:uppercase;margin:0 0 12px;">Guest details</p>
        <table role="presentation" width="100%" cellspacing="0" cellpadding="0" style="border-collapse:collapse"><tr><td style="padding:10px 0;border-bottom:1px solid #E2EAF0;color:#617386;font:13px Arial,Helvetica,sans-serif;width:45%;vertical-align:top">Guest name</td><td style="padding:10px 0;border-bottom:1px solid #E2EAF0;color:#142638;font:700 14px Arial,Helvetica,sans-serif;text-align:right;vertical-align:top;word-break:break-word">{{GuestName}}</td></tr><tr><td style="padding:10px 0;border-bottom:1px solid #E2EAF0;color:#617386;font:13px Arial,Helvetica,sans-serif;width:45%;vertical-align:top">Email</td><td style="padding:10px 0;border-bottom:1px solid #E2EAF0;color:#142638;font:700 14px Arial,Helvetica,sans-serif;text-align:right;vertical-align:top;word-break:break-word">{{GuestEmail}}</td></tr><tr><td style="padding:10px 0;border-bottom:1px solid #E2EAF0;color:#617386;font:13px Arial,Helvetica,sans-serif;width:45%;vertical-align:top">Phone</td><td style="padding:10px 0;border-bottom:1px solid #E2EAF0;color:#142638;font:700 14px Arial,Helvetica,sans-serif;text-align:right;vertical-align:top;word-break:break-word">{{GuestPhone}}</td></tr></table>
        <div style="height:28px"></div>
        <p style="font-size:11px;font-weight:800;letter-spacing:1.3px;color:#527184;text-transform:uppercase;margin:0 0 12px;">Room allocations</p>
        <table role="presentation" width="100%" cellspacing="0" cellpadding="0" style="border-collapse:collapse;width:100%;border:1px solid #E2EAF0;border-radius:10px;background:#fff;table-layout:fixed;"><thead><tr style="background:#F2F7F9"><th align="left" width="28%" style="font:700 11px Arial,Helvetica,sans-serif;text-transform:uppercase;letter-spacing:.5px;color:#617588;padding:13px 10px;text-align:left;white-space:normal">Room type</th><th align="left" width="25%" style="font:700 11px Arial,Helvetica,sans-serif;text-transform:uppercase;letter-spacing:.5px;color:#617588;padding:13px 10px;text-align:left;white-space:normal">Rate plan</th><th align="left" width="14%" style="font:700 11px Arial,Helvetica,sans-serif;text-transform:uppercase;letter-spacing:.5px;color:#617588;padding:13px 10px;text-align:left;white-space:normal">Room</th><th align="left" width="33%" style="font:700 11px Arial,Helvetica,sans-serif;text-transform:uppercase;letter-spacing:.5px;color:#617588;padding:13px 10px;text-align:left;white-space:normal">Stay dates</th></tr></thead><tbody>{{HotelRoomRows}}</tbody></table>
        <div style="margin-top:28px;padding:17px 19px;border-radius:10px;background:#F2F8F8;border-left:3px solid #2FAA8F;color:#4F6C7C;font:13px/20px Arial,Helvetica,sans-serif">This is an internal hotel notification for reservation <strong style="color:#183A4D">{{ReservationId}}</strong>.</div>
        </td></tr>
        <tr><td class="email-pad" style="background:#F6F9FB;padding:22px 35px 26px;border-top:1px solid #E7EEF3;">
        <p style="font:12px/19px Arial,Helvetica,sans-serif;color:#627789;margin:0 0 8px">This is an automated email from {{HotelName}}.</p>
        <p style="font:11px/18px Arial,Helvetica,sans-serif;color:#8CA0AE;margin:0">&copy; {{Year}} {{HotelName}} &nbsp;&middot;&nbsp; Powered by ORA PMS</p>
        </td></tr>
        </table>
        </td></tr></table></body></html>
        """;
        const string provisionalHtml = """
        <!doctype html>
        <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"><meta name="x-apple-disable-message-reformatting"><title>PROVISIONAL RESERVATION — {{HotelName}}</title>
        <style>
          @media screen and (max-width:620px) {
            .email-wrap { width:100%!important; }
            .email-pad { padding-left:22px!important; padding-right:22px!important; }
            .mobile-block { display:block!important;width:100%!important;padding-right:0!important;box-sizing:border-box!important;padding-bottom:9px!important; }
            .mobile-title {font-size:26px!important;line-height:33px!important;}
            .outer-pad {padding:0!important;}
            .small-table th,.small-table td {font-size:11px!important;padding:10px 5px!important;}
          }
        </style></head>
        <body style="margin:0;padding:0;background:#EEF3F6;font-family:Arial,Helvetica,sans-serif;color:#142638;-webkit-text-size-adjust:100%;">
        <div style="display:none!important;font-size:1px;color:#f0f4f7;line-height:1px;opacity:0;max-height:0;max-width:0;overflow:hidden;mso-hide:all">New provisional reservation from {{GuestName}} — {{ReservationId}}.</div>
        <table role="presentation" border="0" cellpadding="0" cellspacing="0" width="100%" style="background:#EEF3F6;border-collapse:collapse;"><tr><td class="outer-pad" style="padding:38px 14px 52px;" align="center">
        <table role="presentation" border="0" cellpadding="0" cellspacing="0" width="600" class="email-wrap" style="width:600px;max-width:600px;background:#fff;border-collapse:separate;border-spacing:0;border-radius:18px;overflow:hidden;box-shadow:0 12px 34px rgba(23,49,70,.07);text-align:left;">
        <tr><td style="height:5px;background:#E4AA55;font-size:0;line-height:5px">&nbsp;</td></tr>
        <tr><td class="email-pad" style="background:#10273E;padding:28px 35px 35px;">
        <table width="100%" cellpadding="0" cellspacing="0" role="presentation"><tr><td style="vertical-align:middle"><p style="margin:0;color:white;font-size:20px;line-height:26px;font-family:Arial,Helvetica,sans-serif;font-weight:800;letter-spacing:-.4px">{{HotelName}}</p></td><td align="right" style="vertical-align:middle;color:#9DB8C8;font-family:Arial,Helvetica,sans-serif;font-size:10px;font-weight:700;letter-spacing:1.2px;white-space:nowrap">ORA PMS</td></tr></table>
        <div style="height:1px;background:#2E465B;margin:22px 0 27px"></div>
        <p style="margin:0 0 9px;color:#7DDBBE;letter-spacing:1.8px;font-weight:800;font-size:11px;line-height:16px;text-transform:uppercase">PROVISIONAL RESERVATION</p>
        <h1 class="mobile-title" style="margin:0;color:#fff;font-family:Arial,Helvetica,sans-serif;font-size:30px;line-height:39px;letter-spacing:-.8px;font-weight:800">A provisional booking arrived.</h1>
        <p style="margin:12px 0 0;color:#C7D7E2;font-size:14px;line-height:22px">Reservation activity notification for your front desk.</p>
        </td></tr>
        <tr><td class="email-pad" style="padding:30px 35px 35px;background:#fff;">
        <p style="margin:0 0 23px;font:14px/23px Arial,Helvetica,sans-serif;color:#617386">A new provisional booking requires attention. Below is the information available in ORA PMS.</p>
        
        <div style="border-radius:12px;padding:18px 20px;background:#F4F8FA;border:1px solid #E2EAF0;margin:0 0 25px">
        <table width="100%" cellpadding="0" cellspacing="0" role="presentation"><tr><td style="vertical-align:middle"><span style="font-size:11px;letter-spacing:.9px;color:#617386;text-transform:uppercase;font-weight:700">Booking reference</span><br><strong style="display:inline-block;margin-top:5px;font-size:19px;letter-spacing:.2px;color:#142638">{{ReservationId}}</strong></td><td style="text-align:right;vertical-align:middle"><span style="display:inline-block;border-radius:20px;padding:7px 13px;background:#FFF3DB;color:#9B6714;font-size:11px;font-family:Arial,Helvetica,sans-serif;letter-spacing:.85px;font-weight:800;text-transform:uppercase;">Provisional</span></td></tr></table></div>
        <table role="presentation" cellpadding="0" cellspacing="0" width="100%" style="width:100%;border-collapse:collapse;"><tr><td class="mobile-block" width="50%" style="width:50%;vertical-align:top;padding:0 5px 0 0"><div style="background:#F4F8FA;border-radius:12px;padding:17px 18px;min-height:67px;"><div style="font-family:Arial,Helvetica,sans-serif;font-size:11px;line-height:16px;font-weight:700;letter-spacing:1.1px;text-transform:uppercase;color:#60768b;">Your stay</div><div style="margin-top:7px;font-family:Arial,Helvetica,sans-serif;font-size:16px;line-height:24px;font-weight:700;color:#122e45;">{{StayDates}}</div></div></td><td class="mobile-block" width="50%" style="width:50%;vertical-align:top;padding:0 5px 0 0"><div style="background:#F4F8FA;border-radius:12px;padding:17px 18px;min-height:67px;"><div style="font-family:Arial,Helvetica,sans-serif;font-size:11px;line-height:16px;font-weight:700;letter-spacing:1.1px;text-transform:uppercase;color:#60768b;">Total booking amount</div><div style="margin-top:7px;font-family:Arial,Helvetica,sans-serif;font-size:16px;line-height:24px;font-weight:700;color:#122e45;">{{Currency}} {{GrandTotal}}</div></div></td></tr></table>
        
        <div style="height:25px"></div>
        <p style="font-size:11px;font-weight:800;letter-spacing:1.3px;color:#527184;text-transform:uppercase;margin:0 0 12px;">Guest details</p>
        <table role="presentation" width="100%" cellspacing="0" cellpadding="0" style="border-collapse:collapse"><tr><td style="padding:10px 0;border-bottom:1px solid #E2EAF0;color:#617386;font:13px Arial,Helvetica,sans-serif;width:45%;vertical-align:top">Guest name</td><td style="padding:10px 0;border-bottom:1px solid #E2EAF0;color:#142638;font:700 14px Arial,Helvetica,sans-serif;text-align:right;vertical-align:top;word-break:break-word">{{GuestName}}</td></tr><tr><td style="padding:10px 0;border-bottom:1px solid #E2EAF0;color:#617386;font:13px Arial,Helvetica,sans-serif;width:45%;vertical-align:top">Email</td><td style="padding:10px 0;border-bottom:1px solid #E2EAF0;color:#142638;font:700 14px Arial,Helvetica,sans-serif;text-align:right;vertical-align:top;word-break:break-word">{{GuestEmail}}</td></tr><tr><td style="padding:10px 0;border-bottom:1px solid #E2EAF0;color:#617386;font:13px Arial,Helvetica,sans-serif;width:45%;vertical-align:top">Phone</td><td style="padding:10px 0;border-bottom:1px solid #E2EAF0;color:#142638;font:700 14px Arial,Helvetica,sans-serif;text-align:right;vertical-align:top;word-break:break-word">{{GuestPhone}}</td></tr></table>
        <div style="height:28px"></div>
        <p style="font-size:11px;font-weight:800;letter-spacing:1.3px;color:#527184;text-transform:uppercase;margin:0 0 12px;">Room allocations</p>
        <table role="presentation" width="100%" cellspacing="0" cellpadding="0" style="border-collapse:collapse;width:100%;border:1px solid #E2EAF0;border-radius:10px;background:#fff;table-layout:fixed;"><thead><tr style="background:#F2F7F9"><th align="left" width="28%" style="font:700 11px Arial,Helvetica,sans-serif;text-transform:uppercase;letter-spacing:.5px;color:#617588;padding:13px 10px;text-align:left;white-space:normal">Room type</th><th align="left" width="25%" style="font:700 11px Arial,Helvetica,sans-serif;text-transform:uppercase;letter-spacing:.5px;color:#617588;padding:13px 10px;text-align:left;white-space:normal">Rate plan</th><th align="left" width="14%" style="font:700 11px Arial,Helvetica,sans-serif;text-transform:uppercase;letter-spacing:.5px;color:#617588;padding:13px 10px;text-align:left;white-space:normal">Room</th><th align="left" width="33%" style="font:700 11px Arial,Helvetica,sans-serif;text-transform:uppercase;letter-spacing:.5px;color:#617588;padding:13px 10px;text-align:left;white-space:normal">Stay dates</th></tr></thead><tbody>{{HotelRoomRows}}</tbody></table>
        <div style="margin-top:28px;padding:17px 19px;border-radius:10px;background:#F2F8F8;border-left:3px solid #2FAA8F;color:#4F6C7C;font:13px/20px Arial,Helvetica,sans-serif">This is an internal hotel notification for reservation <strong style="color:#183A4D">{{ReservationId}}</strong>.</div>
        </td></tr>
        <tr><td class="email-pad" style="background:#F6F9FB;padding:22px 35px 26px;border-top:1px solid #E7EEF3;">
        <p style="font:12px/19px Arial,Helvetica,sans-serif;color:#627789;margin:0 0 8px">This is an automated email from {{HotelName}}.</p>
        <p style="font:11px/18px Arial,Helvetica,sans-serif;color:#8CA0AE;margin:0">&copy; {{Year}} {{HotelName}} &nbsp;&middot;&nbsp; Powered by ORA PMS</p>
        </td></tr>
        </table>
        </td></tr></table></body></html>
        """;
        var template = provisional ? provisionalHtml : confirmedHtml;
        return template
            .Replace("{{HotelName}}", EscapeEmailHtml(hotelName), StringComparison.Ordinal)
            .Replace("{{GuestName}}", EscapeEmailHtml(guestName), StringComparison.Ordinal)
            .Replace("{{GuestEmail}}", EscapeEmailHtml(guestEmail), StringComparison.Ordinal)
            .Replace("{{GuestPhone}}", EscapeEmailHtml(guestPhone), StringComparison.Ordinal)
            .Replace("{{ReservationId}}", EscapeEmailHtml(regId), StringComparison.Ordinal)
            .Replace("{{StayDates}}", EscapeEmailHtml(stayDates), StringComparison.Ordinal)
            .Replace("{{Currency}}", EscapeEmailHtml(currency), StringComparison.Ordinal)
            .Replace("{{GrandTotal}}", total.ToString("0.00", CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{{HotelRoomRows}}", hotelRoomRows, StringComparison.Ordinal)
            .Replace("{{Year}}", DateTime.UtcNow.Year.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    private async Task RecordCreationEmailFailuresAsync(string hotelId, string regId,
        string guestEmail, string hotelEmail, string reason)
    {
        await TryWriteCreationEmailLogAsync(hotelId, regId, "BOOKING_GUEST", guestEmail,
            string.IsNullOrWhiteSpace(guestEmail) ? "Skipped" : "Failed",
            string.IsNullOrWhiteSpace(guestEmail) ? "Recipient address missing" : reason, claim: true);
        await TryWriteCreationEmailLogAsync(hotelId, regId, "BOOKING_HOTEL", hotelEmail,
            "Failed", reason, claim: true);
    }

    private async Task<string> SendCreationEmailAsync(string hotelId, string regId, string emailType,
        string recipient, string subject, string html, CreationEmailSettings settings)
    {
        if (!IsValidEmail(recipient))
        {
            _logger.LogWarning("Reservation {RegId}: {Type} email skipped because recipient is missing or invalid.", regId, emailType);
            await TryWriteCreationEmailLogAsync(hotelId, regId, emailType, recipient, "Skipped", "Recipient address missing or invalid", claim: true);
            return "Skipped (recipient email missing)";
        }

        // A unique (hotel_id, reg_id, email_type) key on EmailSendLogTB prevents
        // duplicate sends when creation processing is retried.
        var claimed = await TryWriteCreationEmailLogAsync(hotelId, regId, emailType,
            recipient, "Pending", "Preparing confirmation email", claim: true);
        if (claimed == false) return "Already processed";
        try
        {
            using var msg = new MailMessage
            {
                From = new MailAddress(settings.FromEmail,
                    string.IsNullOrWhiteSpace(settings.FromName) ? settings.FromEmail : settings.FromName),
                Subject = subject,
                Body = html,
                IsBodyHtml = true
            };
            msg.To.Add(recipient);
            using var smtp = new SmtpClient(settings.Host, settings.Port)
            {
                EnableSsl = settings.UseSsl,
                UseDefaultCredentials = false,
                Credentials = new NetworkCredential(settings.SmtpUser, settings.Password),
                DeliveryMethod = SmtpDeliveryMethod.Network,
                Timeout = 15000
            };
            using var emailTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await smtp.SendMailAsync(msg, emailTimeout.Token);
            await TryWriteCreationEmailLogAsync(hotelId, regId, emailType, recipient, "Sent", "SMTP accepted message", claim: false);
            _logger.LogInformation("Reservation {RegId}: {Type} accepted by SMTP.", regId, emailType);
            return "Sent";
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Reservation {RegId}: {Type} confirmation email failed.", regId, emailType);
            await TryWriteCreationEmailLogAsync(hotelId, regId, emailType, recipient, "Failed", ex.Message, claim: false);
            return "Failed (check email settings/logs)";
        }
    }

    // null means the log could not be written; notification still gets attempted.
    private async Task<bool?> TryWriteCreationEmailLogAsync(string hotelId, string regId,
        string type, string to, string status, string message, bool claim)
    {
        try
        {
            await using var cn = new SqlConnection(_connectionString);
            await cn.OpenAsync(CancellationToken.None);
            // Compatibility with logs written before the email-type rename.
            // Otherwise a reprocessed reservation could send the same email twice.
            if (claim && (type == "BOOKING_GUEST" || type == "BOOKING_HOTEL"))
            {
                await using var oldLogCmd = new SqlCommand(@"
SELECT CASE WHEN EXISTS (
    SELECT 1 FROM dbo.EmailSendLogTB
    WHERE hotel_id = @hotel AND reg_id = @reg
      AND email_type = @legacyType
) THEN 1 ELSE 0 END;", cn);
                oldLogCmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                oldLogCmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
                oldLogCmd.Parameters.Add("@legacyType", SqlDbType.VarChar, 50).Value = "MVC_" + type;
                var alreadyLogged = Convert.ToInt32(await oldLogCmd.ExecuteScalarAsync(CancellationToken.None));
                if (alreadyLogged != 0)
                {
                    _logger.LogInformation("Reservation {RegId}: legacy {Type} log exists; suppressing duplicate.", regId, type);
                    return false;
                }
            }
            await using var cmd = new SqlCommand(claim ? @"
INSERT INTO dbo.EmailSendLogTB(hotel_id,reg_id,email_type,ToEmail,Status,Message)
VALUES(@hotel,@reg,@type,@to,@status,@message);" : @"
UPDATE dbo.EmailSendLogTB SET Status=@status,Message=@message
WHERE hotel_id=@hotel AND reg_id=@reg AND email_type=@type;", cn);
            cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            cmd.Parameters.Add("@reg", SqlDbType.VarChar, 50).Value = regId;
            cmd.Parameters.Add("@type", SqlDbType.VarChar, 50).Value = type;
            cmd.Parameters.Add("@to", SqlDbType.VarChar, 180).Value = to ?? string.Empty;
            cmd.Parameters.Add("@status", SqlDbType.VarChar, 30).Value = status;
            cmd.Parameters.Add("@message", SqlDbType.NVarChar, 1000).Value = message.Length > 1000 ? message[..1000] : message;
            await cmd.ExecuteNonQueryAsync(CancellationToken.None);
            return true;
        }
        catch (SqlException ex) when (claim && (ex.Number == 2601 || ex.Number == 2627))
        {
            _logger.LogWarning("Reservation {RegId}: duplicate {Type} email log; suppressing resend.", regId, type);
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Reservation {RegId}: unable to persist {Type} email audit.", regId, type);
            return null;
        }
    }

    private async Task<PaymentLinkSendResult> SendPaymentLinkEmailAsync(
        string hotelId, string toEmail, string regId, decimal amount, string currencyCode, string checkoutUrl, DateTime? deadline, CancellationToken ct)
    {
        try
        {
            string hotelName = "Hotel";
            CreationEmailSettings settings;
            await using (var cn = new SqlConnection(_connectionString))
            {
                await cn.OpenAsync(ct);
                var smtpLookup = await LoadCreationSmtpAsync(cn, hotelId, ct);
                if (smtpLookup.Settings is null)
                    return PaymentLinkFail(smtpLookup.FailureReason);
                settings = smtpLookup.Settings;
                await using var nameCmd = new SqlCommand(@"
SELECT TOP (1) ISNULL(name,'Hotel') FROM dbo.HotelsSignUpTB
WHERE CONVERT(varchar(50),hotel_id)=@hotel;", cn);
                nameCmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                hotelName = Convert.ToString(await nameCmd.ExecuteScalarAsync(ct))?.Trim() ?? "Hotel";
            }
            var deadlineText = deadline.HasValue
                ? deadline.Value.ToString("dd MMM yyyy HH:mm", CultureInfo.InvariantCulture)
                : "Not specified";
            var html = BuildPaymentLinkHtml(
                hotelName, regId, currencyCode, amount, deadlineText, checkoutUrl);
            using var msg=new MailMessage(); msg.From=new MailAddress(settings.FromEmail,string.IsNullOrWhiteSpace(settings.FromName)?settings.FromEmail:settings.FromName); msg.To.Add(toEmail); msg.Subject=$"Payment Link - Reservation {regId}"; msg.Body=html; msg.IsBodyHtml=true;
            using var smtp=new SmtpClient(settings.Host,settings.Port){EnableSsl=settings.UseSsl,UseDefaultCredentials=false,Credentials=new NetworkCredential(settings.SmtpUser,settings.Password),DeliveryMethod=SmtpDeliveryMethod.Network,Timeout=30000};
            await smtp.SendMailAsync(msg);
            ct.ThrowIfCancellationRequested();
            return new PaymentLinkSendResult { Success=true, Message="Payment link sent successfully.", CheckoutUrl=checkoutUrl };
        }
        catch(Exception ex){_logger.LogError(ex,"Payment-link email failed for reservation {RegId}.",regId);return PaymentLinkFail("Payment link was created, but the email could not be sent. " + ex.Message);}
    }

    private static string BuildPaymentLinkHtml(
        string hotelName, string regId, string currency, decimal amount,
        string deadlineText, string checkoutUrl)
    {
        const string template = """
        <!doctype html>
        <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"><meta name="x-apple-disable-message-reformatting"><title>SECURE PAYMENT — {{HotelName}}</title>
        <style>
          @media screen and (max-width:620px) {
            .email-wrap { width:100%!important; }
            .email-pad { padding-left:22px!important; padding-right:22px!important; }
            .mobile-block { display:block!important;width:100%!important;padding-right:0!important;box-sizing:border-box!important;padding-bottom:9px!important; }
            .mobile-title {font-size:26px!important;line-height:33px!important;}
            .outer-pad {padding:0!important;}
            .small-table th,.small-table td {font-size:11px!important;padding:10px 5px!important;}
          }
        </style></head>
        <body style="margin:0;padding:0;background:#EEF3F6;font-family:Arial,Helvetica,sans-serif;color:#142638;-webkit-text-size-adjust:100%;">
        <div style="display:none!important;font-size:1px;color:#f0f4f7;line-height:1px;opacity:0;max-height:0;max-width:0;overflow:hidden;mso-hide:all">Secure payment request for {{ReservationId}}.</div>
        <table role="presentation" border="0" cellpadding="0" cellspacing="0" width="100%" style="background:#EEF3F6;border-collapse:collapse;"><tr><td class="outer-pad" style="padding:38px 14px 52px;" align="center">
        <table role="presentation" border="0" cellpadding="0" cellspacing="0" width="600" class="email-wrap" style="width:600px;max-width:600px;background:#fff;border-collapse:separate;border-spacing:0;border-radius:18px;overflow:hidden;box-shadow:0 12px 34px rgba(23,49,70,.07);text-align:left;">
        <tr><td style="height:5px;background:#2FAA8F;font-size:0;line-height:5px">&nbsp;</td></tr>
        <tr><td class="email-pad" style="background:#10273E;padding:28px 35px 35px;">
        <table width="100%" cellpadding="0" cellspacing="0" role="presentation"><tr><td style="vertical-align:middle"><p style="margin:0;color:white;font-size:20px;line-height:26px;font-family:Arial,Helvetica,sans-serif;font-weight:800;letter-spacing:-.4px">{{HotelName}}</p></td><td align="right" style="vertical-align:middle;color:#9DB8C8;font-family:Arial,Helvetica,sans-serif;font-size:10px;font-weight:700;letter-spacing:1.2px;white-space:nowrap">ORA PMS</td></tr></table>
        <div style="height:1px;background:#2E465B;margin:22px 0 27px"></div>
        <p style="margin:0 0 9px;color:#7DDBBE;letter-spacing:1.8px;font-weight:800;font-size:11px;line-height:16px;text-transform:uppercase">SECURE PAYMENT</p>
        <h1 class="mobile-title" style="margin:0;color:#fff;font-family:Arial,Helvetica,sans-serif;font-size:30px;line-height:39px;letter-spacing:-.8px;font-weight:800">Complete your payment.</h1>
        <p style="margin:12px 0 0;color:#C7D7E2;font-size:14px;line-height:22px">Secure payment information for your hotel reservation.</p>
        </td></tr>
        <tr><td class="email-pad" style="padding:30px 35px 35px;background:#fff;">
        <p style="margin:0 0 24px;font:14px/24px Arial,Helvetica,sans-serif;color:#617386">Please complete the outstanding payment for reservation <strong style="color:#142638">{{ReservationId}}</strong> using the secure checkout link below.</p>
        <div style="background:#F3F8FA;border:1px solid #E2EAF0;border-radius:13px;padding:26px 23px;text-align:center;margin-bottom:25px">
        <p style="margin:0;font-size:11px;color:#617386;font-weight:800;letter-spacing:1.4px;text-transform:uppercase">Amount to pay</p>
        <div style="font-size:32px;font-weight:800;color:#10273E;line-height:44px;margin:8px 0 6px">{{Currency}} {{AmountDue}}</div>
        <p style="margin:0;font:13px/21px Arial,Helvetica,sans-serif;color:#627789">Payment deadline: <strong style="color:#183A4D">{{PayBy}}</strong></p>
        </div>
        <div style="text-align:center;margin:0 0 26px"><table role="presentation" align="center" cellspacing="0" cellpadding="0"><tr><td><table role="presentation" cellspacing="0" cellpadding="0" style="border-collapse:separate;"><tr><td style="border-radius:9px;background:#2FAA8F;text-align:center"><a href="{{PaymentUrl}}" style="display:inline-block;text-decoration:none;border:1px solid #2FAA8F;border-radius:9px;color:#fff;font:700 14px Arial,Helvetica,sans-serif;padding:15px 24px;">Pay securely &nbsp;&rsaquo;</a></td></tr></table></td></tr></table></div>
        <div style="padding:18px 19px;background:#F8FAFB;border-left:3px solid #C4D5DD;border-radius:8px;color:#617386;font:12px/20px Arial,Helvetica,sans-serif;overflow-wrap:anywhere;word-break:break-word"><strong style="color:#344B5B">Having trouble with the button?</strong><br>Copy and paste this secure link into your browser:<br><a href="{{PaymentUrl}}" style="color:#167D72;text-decoration:underline;word-break:break-all">{{PaymentUrl}}</a></div>
        <p style="margin:20px 0 0;font:12px/20px Arial,Helvetica,sans-serif;color:#617386">For your security, complete payment using the secure link only. Do not email your payment card details.</p>
        </td></tr>
        <tr><td class="email-pad" style="background:#F6F9FB;padding:22px 35px 26px;border-top:1px solid #E7EEF3;">
        <p style="font:12px/19px Arial,Helvetica,sans-serif;color:#627789;margin:0 0 8px">This is an automated email from {{HotelName}}.</p>
        <p style="font:11px/18px Arial,Helvetica,sans-serif;color:#8CA0AE;margin:0">&copy; {{Year}} {{HotelName}} &nbsp;&middot;&nbsp; Powered by ORA PMS</p>
        </td></tr>
        </table>
        </td></tr></table></body></html>
        """;
        return template
            .Replace("{{HotelName}}", EscapeEmailHtml(hotelName), StringComparison.Ordinal)
            .Replace("{{ReservationId}}", EscapeEmailHtml(regId), StringComparison.Ordinal)
            .Replace("{{Currency}}", EscapeEmailHtml(currency), StringComparison.Ordinal)
            .Replace("{{AmountDue}}", amount.ToString("0.00", CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{{PayBy}}", EscapeEmailHtml(deadlineText), StringComparison.Ordinal)
            .Replace("{{PaymentUrl}}", EscapeEmailHtml(checkoutUrl), StringComparison.Ordinal)
            .Replace("{{Year}}", DateTime.UtcNow.Year.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    private static string DecryptEmailPassword(string encrypted)
    {
        if (string.IsNullOrWhiteSpace(encrypted)) return string.Empty;
        var entropy=Encoding.UTF8.GetBytes("ORA_PMS_EMAIL_SETTINGS_V1");
        var bytes=Convert.FromBase64String(encrypted);
        return Encoding.UTF8.GetString(ProtectedData.Unprotect(bytes,entropy,DataProtectionScope.LocalMachine));
    }
    private static bool IsValidEmail(string value) => !string.IsNullOrWhiteSpace(value) && new System.ComponentModel.DataAnnotations.EmailAddressAttribute().IsValid(value.Trim());
    private static bool IsValidPhone(string value)
    {
        value=(value??string.Empty).Trim(); if(!Regex.IsMatch(value,@"^[+()\-\s0-9]{7,20}$"))return false;
        var digits=value.Count(char.IsDigit); return digits is >=7 and <=15;
    }
    internal static string NormalizeCurrencyCode(string? raw)
    {
        var s=(raw??string.Empty).Trim().ToUpperInvariant();
        return s switch { "£" or "GBP"=>"GBP","$" or "USD"=>"USD","€" or "EUR"=>"EUR","₨" or "PKR"=>"PKR","₹" or "INR"=>"INR","¥" or "JPY"=>"JPY",_=>s.Length==3?s:"GBP" };
    }
    private static PaymentLinkSendResult PaymentLinkFail(string message) => new() { Success=false, Message=message };

    private static CreateReservationResult FailCreate(string message)
        => new() { Success = false, Message = message };

    private static async Task<CreateReservationResult> RollbackFail(SqlTransaction tx, string message)
    {
        try { await tx.RollbackAsync(CancellationToken.None); } catch { }
        return FailCreate(message);
    }

    private static void EnsureSession(string hotelId, string userId)
    {
        if (string.IsNullOrWhiteSpace(hotelId) || string.IsNullOrWhiteSpace(userId))
            throw new UnauthorizedAccessException("Hotel/user session is missing.");
    }

    private static string Clean(string? value, int max)
    {
        var text = (value ?? string.Empty).Trim();
        return text.Length <= max ? text : text[..max];
    }

    private static int SafeInt(object? value)
        => value == null || value == DBNull.Value ? 0 : int.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), out var i) ? i : 0;

    private static decimal SafeDecimal(object? value)
        => value == null || value == DBNull.Value ? 0m : decimal.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Any, CultureInfo.InvariantCulture, out var d) ? d : 0m;

    private static bool SafeBool(object? value)
    {
        if (value == null || value == DBNull.Value) return false;
        if (value is bool b) return b;
        var s = Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim() ?? string.Empty;
        return s == "1" || s.Equals("true", StringComparison.OrdinalIgnoreCase) || s.Equals("yes", StringComparison.OrdinalIgnoreCase);
    }

    private sealed class ReservationSettings
    {
        public bool IsMonthWise { get; set; }
        public string TaxLabel { get; set; } = "GST";
        public bool IsVatProperty { get; set; }
        public decimal GstPercent { get; set; }
        public decimal BedTaxPercent { get; set; }
        public bool TaxSelectionEnabled { get; set; }
        public bool HasPrimaryTaxConfigured { get; set; }
        public bool HasBedTaxConfigured { get; set; }
        public bool HasDiscount { get; set; } = true;
        public bool HasGst { get; set; } = true;
        public bool HasBedTax { get; set; } = true;
        public bool HasProvisional { get; set; } = true;
        public bool HasRoomShuffle { get; set; } = true;
        public bool HasReservationType { get; set; } = true;
    }

    private sealed class PermissionState
    {
        public int MenuId { get; init; }
        public HashSet<string> Allowed { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> All { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool HasAny(params string[] aliases)
        {
            if (MenuId <= 0) return true; // legacy fallback when a page is not mapped
            var configured = aliases.Where(x => !string.IsNullOrWhiteSpace(x) && All.Contains(x)).ToArray();
            return configured.Length == 0 || configured.Any(Allowed.Contains);
        }
    }

    private sealed class ValidatedRoom
    {
        public string CategoryId { get; init; } = string.Empty;
        public string CategoryName { get; init; } = string.Empty;
        public string PlanId { get; init; } = string.Empty;
        public string PlanName { get; init; } = string.Empty;
        public int Count { get; init; }
        public string RoomNo { get; init; } = string.Empty;
        public string GuestName { get; init; } = string.Empty;
        public DateTime ArrivalDate { get; init; }
        public DateTime DepartureDate { get; init; }
        public decimal Rate { get; init; }
        public decimal Discount { get; init; }
        public decimal Gst { get; init; }
        public decimal BedTax { get; init; }
        public decimal Total { get; init; }
        public int StayCount { get; init; }
        public int Adults { get; init; }
        public int Children { get; init; }
        public int Infants { get; init; }
        public List<string> AssignedRooms { get; } = new();
    }

    private sealed class RoomValidationResult
    {
        public bool Success { get; init; }
        public string Message { get; init; } = string.Empty;
        public ValidatedRoom? Room { get; init; }
        public static RoomValidationResult Ok(ValidatedRoom room) => new() { Success = true, Room = room };
        public static RoomValidationResult Fail(string message) => new() { Success = false, Message = message };
    }
}
