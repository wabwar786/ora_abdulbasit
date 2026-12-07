using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Orapmshms.Services.LegacyApi;
using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Data;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace Orapmshms.Controllers
{
    /// <summary>
    /// Website / BNB UK rate lookup. Public routes, HTTP POST body and response
    /// properties are intentionally unchanged for existing callers.
    /// </summary>
    [Route("smartapi/api/rooms")]
    [AllowAnonymous]
    public class RatesController : LegacyApiControllerBase
    {
        public class CategoryAvailabilityRateResponse
        {
            public string HotelId { get; set; }
            public DateTime FromDate { get; set; }
            public DateTime ToDate { get; set; }
            public int Nights { get; set; }
            public List<CategoryAvailabilityRateDto> Data { get; set; } = new List<CategoryAvailabilityRateDto>();
        }

        public class CategoryAvailabilityRateDto
        {
            public string Category { get; set; }
            public string PlanName { get; set; }
            public string Currency { get; set; }
            public string CategoryId { get; set; }
            public string LocalPlanId { get; set; }
            public int AvailableRooms { get; set; }
            public int AdultSpaces { get; set; }
            public int ChildrenSpaces { get; set; }
            public int CotSpaces { get; set; }
            public decimal TotalRate { get; set; }
            public decimal TaxAmount { get; set; }
            public decimal TotalRateWithTax { get; set; }
            public string TaxType { get; set; }
            public decimal TaxPercent { get; set; }
            public decimal BedTaxPerNight { get; set; }
            public int Nights { get; set; }
        }

        public class CategoryAvailabilityRateRequest
        {
            [Required]
            public string HotelId { get; set; }
            [Required]
            public string FromDate { get; set; }
            [Required]
            public string ToDate { get; set; }
        }

        private readonly string _connString = LegacyApiRuntime.ConnectionString;

        // Existing one-night limit is preserved for both website clients.
        private const int MaxNights = 15;

        // Limit SQL pressure per application process, not across all servers.
        private const int MaxConcurrentRateQueries = 2;
        private static readonly SemaphoreSlim RateQuerySlots =
            new SemaphoreSlim(MaxConcurrentRateQueries, MaxConcurrentRateQueries);

        // Bound resource use without changing any rate/availability/tax calculation.
        private const int SqlTimeoutSeconds = 15;
        // Unmodified SQL copied from the original, prior to the optimization rewrite.
        // Preserves matching, duplicate daily-row aggregation, plan ranking and tax math.
        private static readonly string FeaturedRateSql = @"

;WITH DateRange AS

(

    SELECT CAST(@FromDate AS date) AS RateDate

    UNION ALL

    SELECT DATEADD(DAY, 1, RateDate)

    FROM DateRange

    WHERE RateDate < DATEADD(DAY, -1, @ToDate)

),

PlanSource AS

(

    SELECT

        cp.hotel_id,

        Category     = ISNULL(cp.category, ''),

        PlanName     = ISNULL(cp.planname, ''),

        Currency     = ISNULL(cp.currency, ''),

        CategoryId   = ISNULL(CAST(cp.category_id AS varchar(50)), ''),

        LocalPlanId  = ISNULL(CAST(cp.localplanid AS varchar(50)), ''),

        PlanRate     = ISNULL(TRY_CONVERT(decimal(18,2), cp.rate), 0),

        PlanBaseRate = ISNULL(TRY_CONVERT(decimal(18,2), cp.baserate), 0),

        RN = ROW_NUMBER() OVER

        (

            PARTITION BY cp.hotel_id, cp.category_id, cp.localplanid

            ORDER BY cp.ID DESC

        )

    FROM dbo.category_plan cp

    WHERE cp.hotel_id = @HotelId

      AND (cp.planname = 'Website Rate' or cp.planname = 'RO Flexi')

      AND ISNULL(CAST(cp.category_id AS varchar(50)), '') <> ''

      AND ISNULL(CAST(cp.localplanid AS varchar(50)), '') <> ''

),

PlanData AS

(

    SELECT

        ps.hotel_id,

        ps.Category,

        ps.PlanName,

        ps.Currency,

        ps.CategoryId,

        ps.LocalPlanId,

        ps.PlanRate,

        ps.PlanBaseRate

    FROM PlanSource ps

    WHERE ps.RN = 1

      -- If stop_sell = 1 on ANY selected stay date,
      -- do not return this specific rate plan.
      AND NOT EXISTS
      (
          SELECT 1
          FROM dbo.datesrates ss
          WHERE ss.hotel_id = ps.hotel_id
            AND ISNULL(CAST(ss.category_id AS varchar(50)), '') = ps.CategoryId
            AND ISNULL(CAST(ss.planid AS varchar(50)), '') = ps.LocalPlanId
            AND CAST(ss.[date] AS date) >= @FromDate
            AND CAST(ss.[date] AS date) < @ToDate
            AND ISNULL(TRY_CONVERT(int, ss.stop_sell), 0) = 1
      )

),

DailyRates AS

(

    SELECT

        dr.hotel_id,

        RateDate      = CAST(dr.[date] AS date),

        CategoryId    = ISNULL(CAST(dr.category_id AS varchar(50)), ''),

        PlanId        = ISNULL(CAST(dr.planid AS varchar(50)), ''),

        DailyRate     = ISNULL(TRY_CONVERT(decimal(18,2), dr.rate), 0),

        DailyBaseRate = ISNULL(TRY_CONVERT(decimal(18,2), dr.baserate), 0)

    FROM dbo.datesrates dr

    WHERE dr.hotel_id = @HotelId

      AND CAST(dr.[date] AS date) >= @FromDate

      AND CAST(dr.[date] AS date) < @ToDate

),

AvailabilityAgg AS

(

    SELECT

        pd.CategoryId,

        AvailableRooms = MIN(ISNULL(TRY_CONVERT(int, a.availableroom), 0))

    FROM PlanData pd

    CROSS JOIN DateRange d

    LEFT JOIN dbo.AvailabilityTB a

        ON a.hotel_id = @HotelId

       AND ISNULL(CAST(a.category_id AS varchar(50)), '') = pd.CategoryId

       AND CAST(a.[date] AS date) = d.RateDate

    GROUP BY pd.CategoryId

),

RateAgg AS

(

    SELECT

        pd.Category,

        pd.PlanName,

        pd.Currency,

        pd.CategoryId,

        pd.LocalPlanId,

        TotalRateBeforeTax = CAST(SUM(

            CASE

                WHEN dr.DailyRate IS NOT NULL AND dr.DailyRate > 0

                    THEN dr.DailyRate

                ELSE pd.PlanRate

            END

        ) AS decimal(18,2)),

        TotalBaseRate = CAST(SUM(

            CASE

                WHEN dr.DailyBaseRate IS NOT NULL AND dr.DailyBaseRate > 0

                    THEN dr.DailyBaseRate

                ELSE pd.PlanBaseRate

            END

        ) AS decimal(18,2)),

        Nights = COUNT(1)

    FROM PlanData pd

    CROSS JOIN DateRange d

    LEFT JOIN DailyRates dr

        ON dr.hotel_id = @HotelId

       AND dr.CategoryId = pd.CategoryId

       AND dr.PlanId = pd.LocalPlanId

       AND dr.RateDate = d.RateDate

    GROUP BY

        pd.Category,

        pd.PlanName,

        pd.Currency,

        pd.CategoryId,

        pd.LocalPlanId

),

RoomCapacity AS

(

    SELECT

        CategoryId = ISNULL(CAST(cr.localcategoryid AS varchar(50)), ''),

        AdultSpaces = MAX(ISNULL(TRY_CONVERT(int, cr.Adult_Spaces), 0)),

        ChildrenSpaces = MAX(ISNULL(TRY_CONVERT(int, cr.Children_Spaces), 0)),

        CotSpaces = MAX(ISNULL(TRY_CONVERT(int, cr.Cot_Spaces), 0))

    FROM dbo.create_room cr

    WHERE cr.hotel_id = @HotelId

      AND cr.category = 'Room Rent'

      AND ISNULL(CAST(cr.localcategoryid AS varchar(50)), '') <> ''

    GROUP BY ISNULL(CAST(cr.localcategoryid AS varchar(50)), '')

),

TaxData AS

(

    SELECT TOP 1

        TaxType =

            CASE

                WHEN TRY_CONVERT(decimal(18,2), NULLIF(t.vat, '')) IS NOT NULL

                     AND TRY_CONVERT(decimal(18,2), NULLIF(t.vat, '')) > 0 THEN 'VAT'

                WHEN TRY_CONVERT(decimal(18,2), NULLIF(t.gst, '')) IS NOT NULL

                     AND TRY_CONVERT(decimal(18,2), NULLIF(t.gst, '')) > 0 THEN 'GST'

                ELSE 'None'

            END,

        TaxPercent =

            CASE

                WHEN TRY_CONVERT(decimal(18,2), NULLIF(t.vat, '')) IS NOT NULL

                     AND TRY_CONVERT(decimal(18,2), NULLIF(t.vat, '')) > 0

                    THEN TRY_CONVERT(decimal(18,2), NULLIF(t.vat, ''))

                WHEN TRY_CONVERT(decimal(18,2), NULLIF(t.gst, '')) IS NOT NULL

                     AND TRY_CONVERT(decimal(18,2), NULLIF(t.gst, '')) > 0

                    THEN TRY_CONVERT(decimal(18,2), NULLIF(t.gst, ''))

                ELSE 0

            END,

        BedTaxPerNight = ISNULL(TRY_CONVERT(decimal(18,2), t.bedtax), 0),

        IsIncludeInRate =

            CASE

                WHEN ISNULL(TRY_CONVERT(int, t.isincludeinrate), 0) = 1 THEN CAST(1 AS bit)

                ELSE CAST(0 AS bit)

            END

    FROM dbo.taxes t

    WHERE t.hotel_id = @HotelId

    ORDER BY t.id DESC

)

SELECT

    ra.Category,

    ra.PlanName,

    ra.Currency,

    ra.CategoryId,

    ra.LocalPlanId,

    AvailableRooms = ISNULL(av.AvailableRooms, 0),

    AdultSpaces = ISNULL(rc.AdultSpaces, 0),

    ChildrenSpaces = ISNULL(rc.ChildrenSpaces, 0),

    CotSpaces = ISNULL(rc.CotSpaces, 0),

    ra.TotalRateBeforeTax,



    TaxType = ISNULL(td.TaxType, 'None'),

    TaxPercent = ISNULL(td.TaxPercent, 0),

    BedTaxPerNight = ISNULL(td.BedTaxPerNight, 0),

    IsIncludeInRate = ISNULL(td.IsIncludeInRate, 0),



    TaxAmount = CAST(

        (

            CASE

                WHEN ISNULL(td.IsIncludeInRate, 0) = 0 THEN 0

                ELSE (ra.TotalRateBeforeTax * ISNULL(td.TaxPercent, 0) / 100.0)

            END

        )

        +

        (ISNULL(td.BedTaxPerNight, 0) * ra.Nights)

    AS decimal(18,2)),



    TotalRateWithTax = CAST(

        ra.TotalRateBeforeTax

        +

        (

            CASE

                WHEN ISNULL(td.IsIncludeInRate, 0) = 0 THEN 0

                ELSE (ra.TotalRateBeforeTax * ISNULL(td.TaxPercent, 0) / 100.0)

            END
        )
        +
        (ISNULL(td.BedTaxPerNight, 0) * ra.Nights)
    AS decimal(18,2)),
    ra.Nights

FROM RateAgg ra

LEFT JOIN AvailabilityAgg av

    ON av.CategoryId = ra.CategoryId

LEFT JOIN RoomCapacity rc

    ON rc.CategoryId = ra.CategoryId

OUTER APPLY

(

    SELECT *

    FROM TaxData

) td

ORDER BY ra.Category, ra.PlanName, ra.LocalPlanId

OPTION (MAXRECURSION 0);";
        private static readonly string AllRateSql = @"

;WITH DateRange AS

(

    SELECT CAST(@FromDate AS date) AS RateDate

    UNION ALL

    SELECT DATEADD(DAY, 1, RateDate)

    FROM DateRange

    WHERE RateDate < DATEADD(DAY, -1, @ToDate)

),

PlanSource AS

(

    SELECT

        cp.hotel_id,

        Category     = ISNULL(cp.category, ''),

        PlanName     = ISNULL(cp.planname, ''),

        Currency     = ISNULL(cp.currency, ''),

        CategoryId   = ISNULL(CAST(cp.category_id AS varchar(50)), ''),

        LocalPlanId  = ISNULL(CAST(cp.localplanid AS varchar(50)), ''),

        PlanRate     = ISNULL(TRY_CONVERT(decimal(18,2), cp.rate), 0),

        PlanBaseRate = ISNULL(TRY_CONVERT(decimal(18,2), cp.baserate), 0),

        RN = ROW_NUMBER() OVER

        (

            PARTITION BY cp.hotel_id, cp.category_id, cp.localplanid

            ORDER BY cp.ID DESC

        )

    FROM dbo.category_plan cp

    WHERE cp.hotel_id = @HotelId

      AND ISNULL(CAST(cp.category_id AS varchar(50)), '') <> ''

      AND ISNULL(CAST(cp.localplanid AS varchar(50)), '') <> ''

),

PlanData AS

(

    SELECT

        ps.hotel_id,

        ps.Category,

        ps.PlanName,

        ps.Currency,

        ps.CategoryId,

        ps.LocalPlanId,

        ps.PlanRate,

        ps.PlanBaseRate

    FROM PlanSource ps

    WHERE ps.RN = 1

      -- If stop_sell = 1 on ANY selected stay date,
      -- do not return this specific rate plan.
      AND NOT EXISTS
      (
          SELECT 1
          FROM dbo.datesrates ss
          WHERE ss.hotel_id = ps.hotel_id
            AND ISNULL(CAST(ss.category_id AS varchar(50)), '') = ps.CategoryId
            AND ISNULL(CAST(ss.planid AS varchar(50)), '') = ps.LocalPlanId
            AND CAST(ss.[date] AS date) >= @FromDate
            AND CAST(ss.[date] AS date) < @ToDate
            AND ISNULL(TRY_CONVERT(int, ss.stop_sell), 0) = 1
      )

),

DailyRates AS

(

    SELECT

        dr.hotel_id,

        RateDate      = CAST(dr.[date] AS date),

        CategoryId    = ISNULL(CAST(dr.category_id AS varchar(50)), ''),

        PlanId        = ISNULL(CAST(dr.planid AS varchar(50)), ''),

        DailyRate     = ISNULL(TRY_CONVERT(decimal(18,2), dr.rate), 0),

        DailyBaseRate = ISNULL(TRY_CONVERT(decimal(18,2), dr.baserate), 0)

    FROM dbo.datesrates dr

    WHERE dr.hotel_id = @HotelId

      AND CAST(dr.[date] AS date) >= @FromDate

      AND CAST(dr.[date] AS date) < @ToDate

),

AvailabilityAgg AS

(

    SELECT

        pd.CategoryId,

        AvailableRooms = MIN(ISNULL(TRY_CONVERT(int, a.availableroom), 0))

    FROM PlanData pd

    CROSS JOIN DateRange d

    LEFT JOIN dbo.AvailabilityTB a

        ON a.hotel_id = @HotelId

       AND ISNULL(CAST(a.category_id AS varchar(50)), '') = pd.CategoryId

       AND CAST(a.[date] AS date) = d.RateDate

    GROUP BY pd.CategoryId

),

RateAgg AS

(

    SELECT

        pd.Category,

        pd.PlanName,

        pd.Currency,

        pd.CategoryId,

        pd.LocalPlanId,

        TotalRateBeforeTax = CAST(SUM(

            CASE

                WHEN dr.DailyRate IS NOT NULL AND dr.DailyRate > 0

                    THEN dr.DailyRate

                ELSE pd.PlanRate

            END

        ) AS decimal(18,2)),

        TotalBaseRate = CAST(SUM(

            CASE

                WHEN dr.DailyBaseRate IS NOT NULL AND dr.DailyBaseRate > 0

                    THEN dr.DailyBaseRate

                ELSE pd.PlanBaseRate

            END

        ) AS decimal(18,2)),

        Nights = COUNT(1)

    FROM PlanData pd

    CROSS JOIN DateRange d

    LEFT JOIN DailyRates dr

        ON dr.hotel_id = @HotelId

       AND dr.CategoryId = pd.CategoryId

       AND dr.PlanId = pd.LocalPlanId

       AND dr.RateDate = d.RateDate

    GROUP BY

        pd.Category,

        pd.PlanName,

        pd.Currency,

        pd.CategoryId,

        pd.LocalPlanId

),

RoomCapacity AS

(

    SELECT

        CategoryId = ISNULL(CAST(cr.localcategoryid AS varchar(50)), ''),

        AdultSpaces = MAX(ISNULL(TRY_CONVERT(int, cr.Adult_Spaces), 0)),

        ChildrenSpaces = MAX(ISNULL(TRY_CONVERT(int, cr.Children_Spaces), 0)),

        CotSpaces = MAX(ISNULL(TRY_CONVERT(int, cr.Cot_Spaces), 0))

    FROM dbo.create_room cr

    WHERE cr.hotel_id = @HotelId

      AND cr.category = 'Room Rent'

      AND ISNULL(CAST(cr.localcategoryid AS varchar(50)), '') <> ''

    GROUP BY ISNULL(CAST(cr.localcategoryid AS varchar(50)), '')

),

TaxData AS

(

    SELECT TOP 1

        TaxType =

            CASE

                WHEN TRY_CONVERT(decimal(18,2), NULLIF(t.vat, '')) IS NOT NULL

                     AND TRY_CONVERT(decimal(18,2), NULLIF(t.vat, '')) > 0 THEN 'VAT'

                WHEN TRY_CONVERT(decimal(18,2), NULLIF(t.gst, '')) IS NOT NULL

                     AND TRY_CONVERT(decimal(18,2), NULLIF(t.gst, '')) > 0 THEN 'GST'

                ELSE 'None'

            END,

        TaxPercent =

            CASE

                WHEN TRY_CONVERT(decimal(18,2), NULLIF(t.vat, '')) IS NOT NULL

                     AND TRY_CONVERT(decimal(18,2), NULLIF(t.vat, '')) > 0

                    THEN TRY_CONVERT(decimal(18,2), NULLIF(t.vat, ''))

                WHEN TRY_CONVERT(decimal(18,2), NULLIF(t.gst, '')) IS NOT NULL

                     AND TRY_CONVERT(decimal(18,2), NULLIF(t.gst, '')) > 0

                    THEN TRY_CONVERT(decimal(18,2), NULLIF(t.gst, ''))

                ELSE 0

            END,

        BedTaxPerNight = ISNULL(TRY_CONVERT(decimal(18,2), t.bedtax), 0),

        IsIncludeInRate =

            CASE

                WHEN ISNULL(TRY_CONVERT(int, t.isincludeinrate), 0) = 1 THEN CAST(1 AS bit)

                ELSE CAST(0 AS bit)

            END

    FROM dbo.taxes t

    WHERE t.hotel_id = @HotelId

    ORDER BY t.id DESC

)

SELECT

    ra.Category,

    ra.PlanName,

    ra.Currency,

    ra.CategoryId,

    ra.LocalPlanId,

    AvailableRooms = ISNULL(av.AvailableRooms, 0),

    AdultSpaces = ISNULL(rc.AdultSpaces, 0),

    ChildrenSpaces = ISNULL(rc.ChildrenSpaces, 0),

    CotSpaces = ISNULL(rc.CotSpaces, 0),

    ra.TotalRateBeforeTax,



    TaxType = ISNULL(td.TaxType, 'None'),

    TaxPercent = ISNULL(td.TaxPercent, 0),

    BedTaxPerNight = ISNULL(td.BedTaxPerNight, 0),

    IsIncludeInRate = ISNULL(td.IsIncludeInRate, 0),



    TaxAmount = CAST(

        (

            CASE

                WHEN ISNULL(td.IsIncludeInRate, 0) = 0 THEN 0

                ELSE (ra.TotalRateBeforeTax * ISNULL(td.TaxPercent, 0) / 100.0)

            END

        )

        +

        (ISNULL(td.BedTaxPerNight, 0) * ra.Nights)

    AS decimal(18,2)),



    TotalRateWithTax = CAST(

        ra.TotalRateBeforeTax

        +

        (

            CASE

                WHEN ISNULL(td.IsIncludeInRate, 0) = 0 THEN 0

                ELSE (ra.TotalRateBeforeTax * ISNULL(td.TaxPercent, 0) / 100.0)

            END

        )

        +

        (ISNULL(td.BedTaxPerNight, 0) * ra.Nights)

    AS decimal(18,2)),



    ra.Nights

FROM RateAgg ra

LEFT JOIN AvailabilityAgg av

    ON av.CategoryId = ra.CategoryId

LEFT JOIN RoomCapacity rc

    ON rc.CategoryId = ra.CategoryId

OUTER APPLY

(

    SELECT *

    FROM TaxData

) td

ORDER BY ra.Category, ra.PlanName, ra.LocalPlanId

OPTION (MAXRECURSION 0);";

        [HttpPost]
        [Route("category-availability-rates")]
        public Task<IActionResult> GetCategoryAvailabilityRates(
            [FromBody] CategoryAvailabilityRateRequest request)
        {
            // Only Website Rate / RO Flexi, as in the original controller.
            return FetchRatesAsync(request, featuredOnly: true);
        }

        [HttpPost]
        [Route("category-availability-allrates")]
        public Task<IActionResult> GetCategoryAvailabilityRatesAll(
            [FromBody] CategoryAvailabilityRateRequest request)
        {
            // The uploaded original action returned "Currently Unavailable" before SQL.
            // The previous performance package activated it. Keep it active here,
            // but run the ORIGINAL all-rates SQL exactly (not the rewritten SQL).
            return FetchRatesAsync(request, featuredOnly: false);
        }

        private async Task<IActionResult> FetchRatesAsync(
            CategoryAvailabilityRateRequest request, bool featuredOnly)
        {
            if (request == null)
                return BadRequest("Request body is required.");
            if (string.IsNullOrWhiteSpace(request.HotelId))
                return BadRequest("HotelId is required.");

            string hotelId = request.HotelId.Trim();
            if (hotelId.Length > 50)
                return BadRequest("HotelId is too long.");

            if (!DateTime.TryParseExact(request.FromDate, "yyyy-MM-dd",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var fromDate))
                return BadRequest("FromDate must be in yyyy-MM-dd format.");

            if (!DateTime.TryParseExact(request.ToDate, "yyyy-MM-dd",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var toDate))
                return BadRequest("ToDate must be in yyyy-MM-dd format.");

            if (toDate <= fromDate)
                return BadRequest("ToDate must be greater than FromDate.");

            int nights = (toDate.Date - fromDate.Date).Days;
            if (nights > MaxNights)
                return BadRequest("Date range cannot exceed " + MaxNights + " nights.");

            bool acquired = false;
            CancellationToken cancellationToken = HttpContext.RequestAborted;

            try
            {
                // Keep a short queue; do not allow unlimited parallel expensive SQL.
                acquired = await RateQuerySlots.WaitAsync(800, cancellationToken);
                if (!acquired)
                    return RetryableFailure("Rate service is busy. Please retry shortly.");

                var rows = new List<CategoryAvailabilityRateDto>();
                using (var conn = new SqlConnection(_connString))
                using (var cmd = new SqlCommand(featuredOnly ? FeaturedRateSql : AllRateSql, conn))
                {
                    cmd.CommandType = CommandType.Text;
                    cmd.CommandTimeout = SqlTimeoutSeconds;
                    // Match original SQL parameter types and coercion behavior.
                    if (featuredOnly)
                    {
                        // The original featured route used AddWithValue (nvarchar).
                        cmd.Parameters.AddWithValue("@HotelId", hotelId);
                    }
                    else
                    {
                        // The original all-rates SQL branch used varchar(20).
                        cmd.Parameters.Add("@HotelId", SqlDbType.VarChar, 20).Value = hotelId;
                    }
                    cmd.Parameters.AddWithValue("@FromDate", fromDate.Date);
                    cmd.Parameters.AddWithValue("@ToDate", toDate.Date);

                    await conn.OpenAsync(cancellationToken);
                    using (var rdr = await cmd.ExecuteReaderAsync(cancellationToken))
                    {
                        while (await rdr.ReadAsync(cancellationToken))
                        {
                            rows.Add(new CategoryAvailabilityRateDto
                            {
                                Category = AsString(rdr["Category"]),
                                PlanName = AsString(rdr["PlanName"]),
                                Currency = AsString(rdr["Currency"]),
                                CategoryId = AsString(rdr["CategoryId"]),
                                LocalPlanId = AsString(rdr["LocalPlanId"]),
                                AvailableRooms = AsInt(rdr["AvailableRooms"]),
                                AdultSpaces = AsInt(rdr["AdultSpaces"]),
                                ChildrenSpaces = AsInt(rdr["ChildrenSpaces"]),
                                CotSpaces = AsInt(rdr["CotSpaces"]),
                                TotalRate = AsDecimal(rdr["TotalRateBeforeTax"]),
                                TaxAmount = AsDecimal(rdr["TaxAmount"]),
                                TotalRateWithTax = AsDecimal(rdr["TotalRateWithTax"]),
                                TaxType = rdr["TaxType"] == DBNull.Value ? "None" : AsString(rdr["TaxType"]),
                                TaxPercent = AsDecimal(rdr["TaxPercent"]),
                                BedTaxPerNight = AsDecimal(rdr["BedTaxPerNight"]),
                                Nights = nights
                            });
                        }
                    }
                }

                return Ok(new CategoryAvailabilityRateResponse
                {
                    HotelId = hotelId,
                    FromDate = fromDate.Date,
                    ToDate = toDate.Date,
                    Nights = nights,
                    Data = rows
                });
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Request cancelled: SQL call is cancelled/disposed.
                return new EmptyResult();
            }
            catch (SqlException ex) when (ex.Number == -2 || ex.Number == 1205)
            {
                HttpContext.RequestServices.GetService<ILoggerFactory>()?
                    .CreateLogger<RatesController>()
                    .LogWarning(ex,
                        "Rate lookup timed out or deadlocked for HotelId={HotelId}, FromDate={FromDate}, Featured={Featured}",
                        hotelId, fromDate, featuredOnly);
                return RetryableFailure("Rates are temporarily busy. Please retry shortly.");
            }
            catch (Exception ex)
            {
                return InternalServerError(new Exception(
                    "Error fetching category rates, availability and tax: " + ex.Message, ex));
            }
            finally
            {
                if (acquired)
                    RateQuerySlots.Release();
            }
        }

        // RoomsTB supplies the room list; payments.res_status determines occupancy.
        public class CheckedInRoomDto
        {
            public string HotelName { get; set; } = string.Empty;
            public string Regid { get; set; } = string.Empty;
            public string RoomNo { get; set; } = string.Empty;
            public string RoomCategory { get; set; } = string.Empty;
            public string RoomStatus { get; set; } = string.Empty;
            public bool IsCheckedIn { get; set; }
            public string ArrivalDate { get; set; } = string.Empty;
            public string DepartureDate { get; set; } = string.Empty;
            public string GuestName { get; set; } = string.Empty;
        }

        public class CheckedInRoomsResponse
        {
            public string HotelId { get; set; } = string.Empty;
            public string HotelName { get; set; } = string.Empty;
            public int Count { get; set; }
            public int CheckedInCount { get; set; }
            public List<CheckedInRoomDto> Data { get; set; } = new List<CheckedInRoomDto>();
        }

        [HttpGet]
        [Route("fetch-rooms")]
        public async Task<IActionResult> GetCheckedInRooms([FromQuery] string? hotelId)
        {
            Response.Headers["Cache-Control"] = "no-store";
            Response.Headers["Referrer-Policy"] = "no-referrer";
            if (string.IsNullOrWhiteSpace(hotelId))
                return BadRequest("hotelId is required.");
            hotelId = hotelId.Trim();
            if (hotelId.Length > 50)
                return BadRequest("hotelId is too long.");

            CancellationToken cancellationToken = HttpContext.RequestAborted;

            const string sql = @"
-- Hotel name comes from the same hotel record used by reservation emails.
SELECT TOP (1)
    HotelName = LTRIM(RTRIM(ISNULL(h.[name], '')))
FROM dbo.HotelsSignUpTB h
WHERE CONVERT(nvarchar(100), h.hotel_id) COLLATE Latin1_General_100_BIN2 = @HotelId;

SELECT
    RoomNo = LTRIM(RTRIM(ISNULL(r.room_no, ''))),
    RoomCategory = LTRIM(RTRIM(ISNULL(r.room_category, ''))),
    RoomStatus = CASE
        WHEN p.IsCheckedIn = 1 THEN 'Check In'
        -- Do not report stale occupancy from the physical room record.
        WHEN LOWER(LTRIM(RTRIM(ISNULL(r.room_status, '')))) IN
             ('occupied', 'check in', 'check-in', 'checked in', 'checked-in', 'in house', 'in-house')
            THEN 'Available'
        ELSE LTRIM(RTRIM(ISNULL(r.room_status, '')))
    END,
    IsCheckedIn = CAST(ISNULL(p.IsCheckedIn, 0) AS bit),
    p.ArrivalDate,
    p.DepartureDate,
    GuestName = CASE WHEN p.IsCheckedIn = 1 THEN COALESCE(
        NULLIF(LTRIM(RTRIM(p.guestname)), ''),
        LTRIM(RTRIM(ISNULL(gi.GuestName, '') + ' ' + ISNULL(gi.LastName, '')))
    ) ELSE '' END,
    p.reg_id
FROM dbo.RoomsTB r
OUTER APPLY
(
    -- At most one current room-rent record per physical room.
    SELECT TOP (1)
        IsCheckedIn = 1,
        p.reg_id,
        p.guestname,
        ArrivalDate = CONVERT(varchar(10), stay.ArrivalDate, 23),
        DepartureDate = CONVERT(varchar(10), stay.DepartureDate, 23)
    FROM dbo.payments p
    CROSS APPLY
    (
        SELECT
            ArrivalDate = COALESCE(
                TRY_CONVERT(date, NULLIF(p.ArrivalDate, ''), 23),
                TRY_CONVERT(date, NULLIF(p.ArrivalDate, ''), 110),
                TRY_CONVERT(date, NULLIF(p.ArrivalDate, ''), 101),
                TRY_CONVERT(date, NULLIF(p.ArrivalDate, ''), 103),
                TRY_CONVERT(date, NULLIF(p.ArrivalDate, ''))
            ),
            DepartureDate = COALESCE(
                TRY_CONVERT(date, NULLIF(p.DepartureDate, ''), 23),
                TRY_CONVERT(date, NULLIF(p.DepartureDate, ''), 110),
                TRY_CONVERT(date, NULLIF(p.DepartureDate, ''), 101),
                TRY_CONVERT(date, NULLIF(p.DepartureDate, ''), 103),
                TRY_CONVERT(date, NULLIF(p.DepartureDate, ''))
            )
    ) stay
    WHERE CONVERT(nvarchar(100), p.hotel_id) COLLATE Latin1_General_100_BIN2 = @HotelId
      AND LTRIM(RTRIM(p.room_no)) = LTRIM(RTRIM(r.room_no))
      AND LTRIM(RTRIM(ISNULL(p.descr, ''))) = 'Room Rent'
      AND LOWER(LTRIM(RTRIM(ISNULL(p.res_status, '')))) IN
          ('check in', 'check-in', 'checked in', 'checked-in')
      AND NULLIF(LTRIM(RTRIM(ISNULL(p.room_no, ''))), '') IS NOT NULL
      AND UPPER(LTRIM(RTRIM(p.room_no))) <> 'UNASSIGNED'
      -- Only show checked-in guests whose scheduled stay includes today.
      -- Departure day is inclusive; overdue and invalid/missing dates are excluded.
      AND stay.ArrivalDate <= CAST(GETDATE() AS date)
      AND stay.DepartureDate >= CAST(GETDATE() AS date)
    ORDER BY p.ID DESC
) p
OUTER APPLY
(
    SELECT TOP (1) g.GuestName, g.LastName
    FROM dbo.GuestInformationLogTB g
    WHERE p.IsCheckedIn = 1
      AND CONVERT(nvarchar(100), g.hotel_id) COLLATE Latin1_General_100_BIN2 = @HotelId
      AND g.reg_id = p.reg_id
    ORDER BY g.CreatedAt DESC
) gi
WHERE CONVERT(nvarchar(100), r.Hotel_id) COLLATE Latin1_General_100_BIN2 = @HotelId
ORDER BY TRY_CONVERT(int, r.room_no), r.room_no, r.room_id;";

            try
            {
                var rooms = new List<CheckedInRoomDto>();
                string hotelName = string.Empty;
                int checkedInCount = 0;
                using (var conn = new SqlConnection(_connString))
                {
                    await conn.OpenAsync(cancellationToken);
                    using (var cmd = new SqlCommand(sql, conn))
                    {
                        cmd.CommandType = CommandType.Text;
                        cmd.CommandTimeout = SqlTimeoutSeconds;
                        cmd.Parameters.Add("@HotelId", SqlDbType.NVarChar, 50).Value = hotelId;
                        using (var reader = await cmd.ExecuteReaderAsync(cancellationToken))
                        {
                            if (await reader.ReadAsync(cancellationToken))
                                hotelName = AsString(reader["HotelName"]);

                            if (await reader.NextResultAsync(cancellationToken))
                            {
                                while (await reader.ReadAsync(cancellationToken))
                                {
                                    bool isCheckedIn = reader.GetBoolean(reader.GetOrdinal("IsCheckedIn"));
                                    if (isCheckedIn)
                                        checkedInCount++;
                                    rooms.Add(new CheckedInRoomDto
                                    {
                                        HotelName = hotelName,
                                        RoomNo = AsString(reader["RoomNo"]),
                                        RoomCategory = AsString(reader["RoomCategory"]),
                                        RoomStatus = AsString(reader["RoomStatus"]),
                                        IsCheckedIn = isCheckedIn,
                                        ArrivalDate = AsString(reader["ArrivalDate"]),
                                        DepartureDate = AsString(reader["DepartureDate"]),
                                        GuestName = AsString(reader["GuestName"]),
                                        Regid = AsString(reader["reg_id"])
                                    });
                                }
                            }
                        }
                    }
                }

                return Ok(new CheckedInRoomsResponse
                {
                    HotelId = hotelId,
                    HotelName = hotelName,
                    Count = rooms.Count,
                    CheckedInCount = checkedInCount,
                    Data = rooms
                });
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return new EmptyResult();
            }
            catch (SqlException ex) when (ex.Number == -2 || ex.Number == 1205)
            {
                return RetryableFailure("Checked-in rooms are temporarily busy. Please retry shortly.");
            }
            catch (Exception ex)
            {
                HttpContext.RequestServices.GetService<ILoggerFactory>()?
                    .CreateLogger<RatesController>().LogError(
                        "Checked-in rooms lookup failed. ErrorType={ErrorType}", ex.GetType().Name);
                return CheckedInRoomsError(500, "An error has occurred.");
            }
        }

        private static IActionResult CheckedInRoomsError(int status, string message) => new ContentResult
        {
            Content = JsonConvert.SerializeObject(new { Message = message }),
            ContentType = "application/json; charset=utf-8",
            StatusCode = status
        };

        private IActionResult RetryableFailure(string message)
        {
            Response.Headers["Retry-After"] = "2";
            // Success JSON and DTO naming are unchanged. Busy failures are HTTP 503.
            return new ContentResult
            {
                Content = JsonConvert.SerializeObject(new { Message = message }),
                ContentType = "application/json; charset=utf-8",
                StatusCode = 503
            };
        }

        private static string AsString(object value) =>
            value == DBNull.Value ? string.Empty : Convert.ToString(value) ?? string.Empty;
        private static int AsInt(object value) =>
            value == DBNull.Value ? 0 : Convert.ToInt32(value);
        private static decimal AsDecimal(object value) =>
            value == DBNull.Value ? 0m : Convert.ToDecimal(value);
    }
}
