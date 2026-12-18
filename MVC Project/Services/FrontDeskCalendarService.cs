using System.Data;
using System.Globalization;
using System.Net;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Caching.Memory;
using Orapmshms.Models;
using Orapmshms.Services.Logging;
using Orapmshms.Services.AvailabilityJobs;

namespace Orapmshms.Services;

/// <summary>
/// Fast ASP.NET Core conversion of FrontDeskCalender.aspx.
///
/// Performance rules:
/// - the visible calendar is loaded in one SQL round-trip with multiple result sets;
/// - no SQL is executed per cell, per room or per day;
/// - booking drawer/history data is loaded only when the user opens it;
/// - permission metadata is cached briefly per hotel/user;
/// - heavy availability + Channex recalculation is queued after writes and never blocks the UI request.
/// </summary>
public sealed class FrontDeskCalendarService : IFrontDeskCalendarService
{
    private readonly string _connectionString;
    private readonly IHotelClock _hotelClock;
    private readonly IAvailabilityAutoUpdateQueue _availabilityQueue;
    private readonly ICheckInService _checkInService;
    private readonly IYieldManagementService _yieldManagementService;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IMemoryCache _cache;
    private readonly IAppLogger _logger;
    private readonly FrontDeskCalendarDbLogger _dbLogger;

    private static readonly string[] DateFormats =
    {
        "MM-dd-yyyy", "yyyy-MM-dd", "dd/MM/yyyy", "dd-MM-yyyy", "M/d/yyyy", "M-d-yyyy"
    };

    public FrontDeskCalendarService(
        IConfiguration configuration,
        IHotelClock hotelClock,
        IAvailabilityAutoUpdateQueue availabilityQueue,
        ICheckInService checkInService,
        IYieldManagementService yieldManagementService,
        IHttpClientFactory httpClientFactory,
        IMemoryCache cache,
        IAppLogger logger,
        FrontDeskCalendarDbLogger? dbLogger = null)
    {
        _connectionString = configuration.GetConnectionString("con")
            ?? throw new InvalidOperationException("ConnectionStrings:con is missing.");
        _hotelClock = hotelClock;
        _availabilityQueue = availabilityQueue;
        _checkInService = checkInService;
        _yieldManagementService = yieldManagementService;
        _httpClientFactory = httpClientFactory;
        _cache = cache;
        _logger = logger;
        _dbLogger = dbLogger ?? new FrontDeskCalendarDbLogger(_connectionString, _hotelClock, _logger);
    }

    public async Task<FrontDeskCalendarPageViewModel> GetPageAsync(
        string hotelId, string hotelName, string userId, string userName, string role,
        DateTime? start, CancellationToken ct = default)
    {
        EnsureSession(hotelId, userId);
        var today = _hotelClock.GetHotelToday(hotelId);
        var startDate = (start ?? today).Date;
        var permissionsTask = GetPermissionsAsync(hotelId, userId, role, ct);
        var currencyTask = GetCurrencySymbolAsync(hotelId, ct);
        var paymentCapabilitiesTask = GetPaymentCapabilitiesAsync(hotelId, ct);
        await Task.WhenAll(permissionsTask, currencyTask, paymentCapabilitiesTask);

        var permissions = await permissionsTask;
        permissions.Actions["DragAfterCheckOut"] = await CanDragAfterCheckOutAsync(hotelId, userId, ct);
        var paymentCapabilities = await paymentCapabilitiesTask;

        return new FrontDeskCalendarPageViewModel
        {
            HotelId = hotelId,
            HotelName = hotelName,
            UserId = userId,
            UserName = userName,
            Role = role,
            CurrencySymbol = await currencyTask,
            HotelToday = today,
            StartDate = startDate,
            ViewDays = 20,
            // Same idea as the old WebForms calendar/check-in screens:
            // action permission AND a configured provider are both required.
            CanOnlineCardPayment = permissions.CanOnlineCardPayment && paymentCapabilities.StripeConfigured,
            CanPdqPayment = permissions.CanPdqPayment && (paymentCapabilities.StripeConfigured || paymentCapabilities.CloverConfigured),
            Permissions = permissions
        };
    }

    public async Task<FrontDeskCalendarPayload> GetCalendarAsync(
        string hotelId, string userId, string userName, string role,
        DateTime start, int days, CancellationToken ct = default)
    {
        EnsureSession(hotelId, userId);
        days = Math.Clamp(days <= 0 ? 20 : days, 1, 60);
        start = start.Date;
        var end = start.AddDays(days - 1);
        var hotelNow = _hotelClock.GetHotelNow(hotelId);
        var hotelToday = hotelNow.Date;
        var isCouncil = role.Equals("Council", StringComparison.OrdinalIgnoreCase);

        var categories = new List<FrontDeskCategoryDto>();
        var rooms = new List<FrontDeskRoomDto>();
        var bookings = new List<FrontDeskBookingDto>();
        var blocks = new List<FrontDeskBlockDto>();

        const string sql = @"
SET NOCOUNT ON;

/* 1) Categories */
SELECT
    CONVERT(varchar(100),ISNULL(cr.localcategoryid,'')) AS localcategoryid,
    ISNULL(cr.description,'') AS description,
    ISNULL(TRY_CONVERT(decimal(18,2),cr.rate),0) AS base_rate,
    ISNULL(TRY_CONVERT(int,cr.no_of_rooms),0) AS no_of_rooms,
    ISNULL(s.Occupied,0) AS Occupied,
    ISNULL(s.Dirty,0) AS Dirty,
    ISNULL(s.Available,0) AS Available,
    ISNULL(s.NotBooked,0) AS NotBooked,
    ISNULL(s.Blocked,0) AS Blocked
FROM dbo.create_room cr WITH (READPAST)
OUTER APPLY
(
    SELECT
        COUNT(CASE WHEN r.room_status='Occupied' THEN 1 END) AS Occupied,
        COUNT(CASE WHEN r.room_status IN ('NotClean','CheckOut') THEN 1 END) AS Dirty,
        COUNT(CASE WHEN r.room_status='Available' THEN 1 END) AS Available,
        COUNT(CASE WHEN r.room_status='Not Booked' THEN 1 END) AS NotBooked,
        COUNT(CASE WHEN r.room_status='Blocked' THEN 1 END) AS Blocked
    FROM dbo.RoomsTB r WITH (READPAST)
    WHERE r.Hotel_id=@hotel AND r.room_category=cr.description
) s
WHERE cr.hotel_id=@hotel AND LTRIM(RTRIM(ISNULL(cr.category,'')))='Room Rent'
ORDER BY ISNULL(cr.orderid,999999), cr.description;

/* 2) Physical rooms */
SELECT
    ISNULL(r.room_no,'') AS room_no,
    ISNULL(r.room_category,'') AS room_category,
    ISNULL(CONVERT(varchar(100),cr.localcategoryid),'') AS localcategoryid,
    ISNULL(r.room_status,'') AS room_status,
    ISNULL(CONVERT(nvarchar(4000),r.reason),N'') AS RoomReason,
    CASE WHEN todayBlock.BlockID IS NOT NULL THEN CAST(1 AS bit) ELSE CAST(0 AS bit) END AS HasCurrentBlock,
    ISNULL(todayBlock.BlockReason,N'') AS CurrentBlockReason,
    ISNULL(liveStay.LiveStatus,'') AS LiveStatus,
    liveStay.Arrival AS CurrentStayArrival,
    liveStay.Departure AS CurrentStayDeparture,
    CASE WHEN ISNULL(ca.CouncilAssignmentCount,0) > 0 THEN 1 ELSE 0 END AS IsAssignedToCouncil,
    ca.CouncilAssignmentStartDate,
    ca.CouncilAssignmentEndDate
FROM dbo.RoomsTB r WITH (READPAST)
LEFT JOIN dbo.create_room cr WITH (READPAST)
    ON cr.hotel_id=r.Hotel_id AND cr.description=r.room_category
   AND LTRIM(RTRIM(ISNULL(cr.category,'')))='Room Rent'
OUTER APPLY
(
    -- Status is for the hotel's current day, not the first date of the visible range.
    SELECT TOP (1) b.BlockID, CONVERT(nvarchar(4000),b.Reason) AS BlockReason
    FROM dbo.RoomBlocksTB b WITH (READPAST)
    WHERE b.HotelID=r.Hotel_id AND LTRIM(RTRIM(b.RoomNo))=LTRIM(RTRIM(r.room_no)) AND ISNULL(b.IsActive,0)=1
      AND COALESCE(TRY_CONVERT(date,b.BlockStartDate,110),TRY_CONVERT(date,b.BlockStartDate,23),TRY_CONVERT(date,b.BlockStartDate))<=@hotelToday
      AND COALESCE(TRY_CONVERT(date,b.BlockEndDate,110),TRY_CONVERT(date,b.BlockEndDate,23),TRY_CONVERT(date,b.BlockEndDate))>=@hotelToday
    ORDER BY b.BlockID DESC
) todayBlock
OUTER APPLY
(
    -- Only room-level Room Rent stays that overlap the selected property's TODAY.
    -- Past rows still marked check in must never make a vacant room look occupied.
    SELECT TOP (1) CASE WHEN st.StatusKey IN ('check in','checked in','checkin') THEN 'Occupied'
                        ELSE 'Reserved' END AS LiveStatus,
           st.Arrival, st.Departure
    FROM dbo.payments p
    CROSS APPLY (SELECT
        LOWER(LTRIM(RTRIM(ISNULL(p.res_status,'')))) AS StatusKey,
        COALESCE(TRY_CONVERT(date,p.ArrivalDate,110),TRY_CONVERT(date,p.ArrivalDate,23),TRY_CONVERT(date,p.ArrivalDate,103),TRY_CONVERT(date,p.ArrivalDate)) AS Arrival,
        COALESCE(TRY_CONVERT(date,p.DepartureDate,110),TRY_CONVERT(date,p.DepartureDate,23),TRY_CONVERT(date,p.DepartureDate,103),TRY_CONVERT(date,p.DepartureDate)) AS Departure
    ) st
    LEFT JOIN dbo.ProvisionalReservationDeadlines dl ON dl.hotel_id=p.hotel_id AND dl.reg_id=p.reg_id
    OUTER APPLY (SELECT TOP(1) DATEADD(day,1,COALESCE(TRY_CONVERT(date,g.expirydate,110),TRY_CONVERT(date,g.expirydate,23),TRY_CONVERT(date,g.expirydate,103))) AS Deadline
                 FROM dbo.GuestInformationLogTB g WHERE g.hotel_id=p.hotel_id AND g.reg_id=p.reg_id ORDER BY g.id DESC) gd
    OUTER APPLY (SELECT TOP(1) DATEADD(day,1,COALESCE(TRY_CONVERT(date,n.expirydate,110),TRY_CONVERT(date,n.expirydate,23),TRY_CONVERT(date,n.expirydate,103))) AS Deadline
                 FROM dbo.NewReservationsTB n WHERE n.hotel_id=p.hotel_id AND n.reg_id=p.reg_id ORDER BY n.id DESC) nd
    WHERE p.hotel_id=r.Hotel_id AND LTRIM(RTRIM(p.room_no))=LTRIM(RTRIM(r.room_no))
      AND LTRIM(RTRIM(ISNULL(p.descr,'')))='Room Rent'
      AND (EXISTS (SELECT 1 FROM dbo.GuestInformationLogTB g WHERE g.hotel_id=p.hotel_id AND g.reg_id=p.reg_id)
        OR EXISTS (SELECT 1 FROM dbo.NewReservationsTB n WHERE n.hotel_id=p.hotel_id AND n.reg_id=p.reg_id))
      AND st.Arrival<=@hotelToday
      AND st.Departure>=st.Arrival
      AND (p.actual_checkout_date IS NULL OR TRY_CONVERT(date,p.actual_checkout_date)>@hotelToday)
      AND (
          -- Inclusive departure day for in-house guests who have not checked out.
          (st.StatusKey IN ('check in','checked in','checkin')
              AND st.Departure>=@hotelToday)
          OR (st.StatusKey IN ('reservation','booked','confirmed','provisional','tentative')
              AND st.Departure>@hotelToday
              AND (st.StatusKey NOT IN ('provisional','tentative') OR COALESCE(dl.deadline_at,gd.Deadline,nd.Deadline) IS NULL OR COALESCE(dl.deadline_at,gd.Deadline,nd.Deadline)>@hotelNow))
      )
    ORDER BY CASE WHEN st.StatusKey IN ('check in','checked in','checkin') THEN 0 ELSE 1 END,p.ID DESC
) liveStay
OUTER APPLY
(
    SELECT
        COUNT_BIG(1) AS CouncilAssignmentCount,
        MIN(TRY_CONVERT(date,ura2.FromDate)) AS CouncilAssignmentStartDate,
        MAX(TRY_CONVERT(date,ura2.ToDate)) AS CouncilAssignmentEndDate
    FROM dbo.UserRoomAccess ura2 WITH (READPAST)
    INNER JOIN dbo.Hms_accounts ha WITH (READPAST) ON ha.user_id=ura2.UserId
    WHERE ura2.HotelId=r.Hotel_id
      AND ura2.RoomNo=r.room_no
      AND LOWER(LTRIM(RTRIM(ISNULL(ha.role,''))))='council'
) ca
WHERE r.Hotel_id=@hotel
  AND (@isCouncil=0 OR EXISTS
      (SELECT 1 FROM dbo.UserRoomAccess ura WITH (READPAST)
       WHERE ura.HotelId=r.Hotel_id AND ura.RoomNo=r.room_no AND CONVERT(varchar(100),ura.UserId)=@userId))
ORDER BY ISNULL(cr.orderid,999999), r.room_category, TRY_CONVERT(int,r.room_no), r.room_no;

/* 3) Visible booking bars. payments is authoritative for room-level stays. */
;WITH LatestGuest AS
(
    SELECT *, ROW_NUMBER() OVER(PARTITION BY hotel_id,reg_id ORDER BY id DESC) AS rn
    FROM dbo.GuestInformationLogTB WITH (READPAST)
    WHERE hotel_id=@hotel
),
LatestReservation AS
(
    SELECT *, ROW_NUMBER() OVER(PARTITION BY hotel_id,reg_id ORDER BY id DESC) AS rn
    FROM dbo.NewReservationsTB WITH (READPAST)
    WHERE hotel_id=@hotel
),
PaymentRows AS
(
    SELECT
        p.ID AS PaymentId,
        CONVERT(varchar(100),p.reg_id) AS reg_id,
        ISNULL(CONVERT(varchar(100),g.visit_id),'') AS visit_id,
        ISNULL(LTRIM(RTRIM(p.room_no)),'') AS room_no,
        ISNULL(p.[Type],'') AS room_category,
        ISNULL(CONVERT(varchar(100),cr.localcategoryid),'') AS localcategoryid,
        COALESCE(TRY_CONVERT(date,p.ArrivalDate,110),TRY_CONVERT(date,p.ArrivalDate,23),TRY_CONVERT(date,p.ArrivalDate,103),TRY_CONVERT(date,p.ArrivalDate)) AS ArrivalDate,
        COALESCE(TRY_CONVERT(date,p.DepartureDate,110),TRY_CONVERT(date,p.DepartureDate,23),TRY_CONVERT(date,p.DepartureDate,103),TRY_CONVERT(date,p.DepartureDate)) AS DepartureDate,
        ISNULL(p.res_status,'') AS res_status,
        p.actual_checkout_date AS actual_checkout_date,
        ISNULL(p.rateplanname,'') AS planname,
        ISNULL(TRY_CONVERT(decimal(18,2),p.rate),0) AS row_rate,
        ISNULL(TRY_CONVERT(decimal(18,2),p.GST),0) AS row_gst,
        ISNULL(TRY_CONVERT(decimal(18,2),p.Bed),0) AS row_bed,
        ISNULL(TRY_CONVERT(decimal(18,2),p.discount),0) AS row_discount,
        ISNULL(p.guestname,'') AS room_guest_name,
        ISNULL(p.room_adults,0) AS room_adults,
        ISNULL(p.room_children,0) AS room_children,
        ISNULL(p.room_infants,0) AS room_infants,
        ISNULL(CONVERT(varchar(100),g.visit_id),'') AS master_visit_id,
        ISNULL(g.Bookid,n.Bookid) AS Bookid,
        LTRIM(RTRIM(CONCAT(ISNULL(g.GuestName,n.GuestName),' ',ISNULL(g.LastName,n.LastName)))) AS master_name,
        ISNULL(g.PhoneNo,n.PhoneNo) AS PhoneNo,
        ISNULL(g.Agency,n.Agency) AS Agency,
        ISNULL(g.booking_id,n.booking_id) AS booking_id,
        ISNULL(g.is_virtual,n.is_virtual) AS is_virtual,
        ISNULL(g.createdRole,n.createdRole) AS createdRole,
        ISNULL(CONVERT(varchar(100),g.user_id),CONVERT(varchar(100),n.user_id)) AS created_user_id,
        COALESCE(CONVERT(varchar(19),pd.deadline_at,120),NULLIF(CONVERT(varchar(50),g.expirydate),''),NULLIF(CONVERT(varchar(50),n.expirydate),''),'') AS expirydate,
        ISNULL(TRY_CONVERT(int,g.NumberOfAdults),ISNULL(TRY_CONVERT(int,n.number_of_adult),0)) AS master_adults,
        ISNULL(TRY_CONVERT(int,g.NumberOfMinors),ISNULL(TRY_CONVERT(int,n.number_of_minor),0)) AS master_children,
        ISNULL(TRY_CONVERT(decimal(18,2),u.grand_total),0) AS grand_total,
        ISNULL(TRY_CONVERT(decimal(18,2),u.paid_amount),0) AS paid_amount,
        ISNULL(TRY_CONVERT(decimal(18,2),u.remaining_amount),0) AS remaining_amount,
        ISNULL(TRY_CONVERT(decimal(18,2),u.discount),0) AS discount
    FROM dbo.payments p WITH (READPAST)
    LEFT JOIN dbo.ProvisionalReservationDeadlines pd ON pd.hotel_id=p.hotel_id AND pd.reg_id=p.reg_id
    LEFT JOIN LatestGuest g ON g.hotel_id=p.hotel_id AND g.reg_id=p.reg_id AND g.rn=1
    LEFT JOIN LatestReservation n ON n.hotel_id=p.hotel_id AND n.reg_id=p.reg_id AND n.rn=1
    LEFT JOIN dbo.create_room cr WITH (READPAST)
        ON cr.hotel_id=p.hotel_id AND cr.description=p.[Type]
       AND LTRIM(RTRIM(ISNULL(cr.category,'')))='Room Rent'
    OUTER APPLY
    (
        SELECT TOP (1) pu.grand_total,pu.paid_amount,pu.remaining_amount,pu.discount
        FROM dbo.PaymentsUpdateTB pu WITH (READPAST)
        WHERE pu.hotel_id=p.hotel_id AND pu.reg_id=p.reg_id
        ORDER BY pu.id DESC
    ) u
    WHERE p.hotel_id=@hotel
      -- A payment row can supply room-level details only while the reservation
      -- still exists in one of the two master reservation tables.  This keeps
      -- orphan payment rows from rendering ghost bookings on either calendar.
      AND (g.reg_id IS NOT NULL OR n.reg_id IS NOT NULL)
      AND LTRIM(RTRIM(ISNULL(p.descr,'')))='Room Rent'
      AND LOWER(LTRIM(RTRIM(ISNULL(p.res_status,'')))) IN ('reservation','booked','confirmed','check in','checked in','checkin','check out','checked out','checkout','provisional','tentative')
      AND COALESCE(TRY_CONVERT(date,p.ArrivalDate,110),TRY_CONVERT(date,p.ArrivalDate,23),TRY_CONVERT(date,p.ArrivalDate,103),TRY_CONVERT(date,p.ArrivalDate)) <= @viewEnd
      AND (COALESCE(TRY_CONVERT(date,p.DepartureDate,110),TRY_CONVERT(date,p.DepartureDate,23),TRY_CONVERT(date,p.DepartureDate,103),TRY_CONVERT(date,p.DepartureDate)) >= @viewStart
           OR (p.actual_checkout_date >= @viewStart AND p.actual_checkout_date <= @viewEnd))
      AND
      (
          @isCouncil=0
          OR UPPER(LTRIM(RTRIM(ISNULL(p.room_no,''))))='UNASSIGNED'
          OR EXISTS (SELECT 1 FROM dbo.UserRoomAccess ura WITH (READPAST)
                     WHERE ura.HotelId=p.hotel_id AND ura.RoomNo=p.room_no AND CONVERT(varchar(100),ura.UserId)=@userId)
      )
)
SELECT * FROM PaymentRows
WHERE ArrivalDate IS NOT NULL AND DepartureDate IS NOT NULL
ORDER BY ArrivalDate, DepartureDate, PaymentId;

/* 4) Active room blocks. End date is stored inclusive. */
SELECT
    b.BlockID,
    ISNULL(b.RoomNo,'') AS RoomNo,
    ISNULL(CONVERT(varchar(100),cr.localcategoryid),'') AS localcategoryid,
    ISNULL(r.room_category,cr.description) AS room_category,
    COALESCE(TRY_CONVERT(date,b.BlockStartDate,110),TRY_CONVERT(date,b.BlockStartDate,23),TRY_CONVERT(date,b.BlockStartDate)) AS BlockStartDate,
    COALESCE(TRY_CONVERT(date,b.BlockEndDate,110),TRY_CONVERT(date,b.BlockEndDate,23),TRY_CONVERT(date,b.BlockEndDate)) AS BlockEndDate,
    ISNULL(b.Reason,'') AS Reason,
    CAST('' AS varchar(500)) AS Note
FROM dbo.RoomBlocksTB b WITH (READPAST)
LEFT JOIN dbo.RoomsTB r WITH (READPAST) ON r.Hotel_id=b.HotelID AND r.room_no=b.RoomNo
LEFT JOIN dbo.create_room cr WITH (READPAST)
    ON cr.hotel_id=b.HotelID AND cr.description=r.room_category
   AND LTRIM(RTRIM(ISNULL(cr.category,'')))='Room Rent'
WHERE b.HotelID=@hotel AND ISNULL(b.IsActive,0)=1
  AND COALESCE(TRY_CONVERT(date,b.BlockStartDate,110),TRY_CONVERT(date,b.BlockStartDate,23),TRY_CONVERT(date,b.BlockStartDate)) <= @viewEnd
  AND COALESCE(TRY_CONVERT(date,b.BlockEndDate,110),TRY_CONVERT(date,b.BlockEndDate,23),TRY_CONVERT(date,b.BlockEndDate)) >= @viewStart
ORDER BY BlockStartDate, BlockID;

/* 5) DAILY calendar only. Master reservations without ANY Room Rent row.
      Rows with an existing Room Rent payment (including an unassigned one)
      stay entirely on the established payment-based path above. */
;WITH MasterRows AS
(
    SELECT 1 AS SourcePriority, g.id AS SourceId,
        CONVERT(varchar(100),g.reg_id) AS reg_id,
        ISNULL(g.room_category,'') AS room_category,
        LTRIM(RTRIM(CONCAT(ISNULL(g.GuestName,''),' ',ISNULL(g.LastName,'')))) AS guest_name,
        ISNULL(g.PhoneNo,'') AS phone,
        ISNULL(g.Agency,'') AS agency,
        ISNULL(g.res_status,'') AS res_status,
        COALESCE(TRY_CONVERT(date,g.ArrivalDate,110),TRY_CONVERT(date,g.ArrivalDate,23),TRY_CONVERT(date,g.ArrivalDate,103),TRY_CONVERT(date,g.ArrivalDate)) AS arrival,
        COALESCE(TRY_CONVERT(date,g.DepartureDate,110),TRY_CONVERT(date,g.DepartureDate,23),TRY_CONVERT(date,g.DepartureDate,103),TRY_CONVERT(date,g.DepartureDate)) AS departure,
        ISNULL(CONVERT(varchar(100),g.visit_id),'') AS visit_id,
        ISNULL(CONVERT(varchar(100),g.Bookid),'') AS book_id,
        ISNULL(CONVERT(varchar(100),g.booking_id),'') AS booking_id,
        ISNULL(CONVERT(varchar(50),g.expirydate),'') AS expirydate,
        ISNULL(TRY_CONVERT(int,g.NumberOfAdults),0) AS adults,
        ISNULL(TRY_CONVERT(int,g.NumberOfMinors),0) AS children,
        ISNULL(TRY_CONVERT(decimal(18,2),g.total_amount),0) AS master_total,
        ISNULL(CONVERT(varchar(100),g.noofrooms),'1') AS room_count
    FROM dbo.GuestInformationLogTB g WITH (READPAST)
    WHERE g.hotel_id=@hotel AND LOWER(LTRIM(RTRIM(ISNULL(g.res_status,'')))) IN ('reservation','check in','provisional','tentative','booked','confirmed')

    UNION ALL

    SELECT 2,n.id,CONVERT(varchar(100),n.reg_id),ISNULL(n.room_category,''),
        LTRIM(RTRIM(CONCAT(ISNULL(n.GuestName,''),' ',ISNULL(n.LastName,'')))),
        ISNULL(n.PhoneNo,''),ISNULL(n.Agency,''),ISNULL(n.res_status,''),
        COALESCE(TRY_CONVERT(date,n.ArrivalDate,110),TRY_CONVERT(date,n.ArrivalDate,23),TRY_CONVERT(date,n.ArrivalDate,103),TRY_CONVERT(date,n.ArrivalDate)),
        COALESCE(TRY_CONVERT(date,n.dept_date,110),TRY_CONVERT(date,n.dept_date,23),TRY_CONVERT(date,n.dept_date,103),TRY_CONVERT(date,n.dept_date)),
        CAST('' AS varchar(100)),ISNULL(CONVERT(varchar(100),n.Bookid),''),ISNULL(CONVERT(varchar(100),n.booking_id),''),
        ISNULL(CONVERT(varchar(50),n.expirydate),''),ISNULL(TRY_CONVERT(int,n.number_of_adult),0),
        ISNULL(TRY_CONVERT(int,n.number_of_minor),0),ISNULL(TRY_CONVERT(decimal(18,2),n.total_amount),0),
        ISNULL(CONVERT(varchar(100),n.noofrooms),'1')
    FROM dbo.NewReservationsTB n WITH (READPAST)
    WHERE n.hotel_id=@hotel AND LOWER(LTRIM(RTRIM(ISNULL(n.res_status,'')))) IN ('reservation','check in','provisional','tentative','booked','confirmed')
), RankedMasters AS
(
    SELECT *,ROW_NUMBER() OVER (PARTITION BY reg_id ORDER BY SourcePriority,SourceId DESC) AS rn
    FROM MasterRows
    WHERE arrival<=@viewEnd AND departure>@viewStart AND departure>arrival
)
SELECT m.reg_id,m.room_category,m.guest_name,m.phone,m.agency,m.res_status,
       m.arrival,m.departure,m.visit_id,m.book_id,m.booking_id,
       COALESCE(CONVERT(varchar(19),pd.deadline_at,120),NULLIF(m.expirydate,''),'') AS expirydate,
       m.adults,m.children,m.master_total,m.room_count,
       COALESCE(TRY_CONVERT(decimal(18,2),pu.grand_total),m.master_total) AS grand_total,
       ISNULL(TRY_CONVERT(decimal(18,2),pu.paid_amount),0) AS paid_amount,
       ISNULL(TRY_CONVERT(decimal(18,2),pu.remaining_amount),
              COALESCE(TRY_CONVERT(decimal(18,2),pu.grand_total),m.master_total)) AS remaining_amount
FROM RankedMasters m
LEFT JOIN dbo.ProvisionalReservationDeadlines pd ON pd.hotel_id=@hotel AND pd.reg_id=m.reg_id
OUTER APPLY (SELECT TOP (1) grand_total,paid_amount,remaining_amount
             FROM dbo.PaymentsUpdateTB WHERE hotel_id=@hotel AND reg_id=m.reg_id ORDER BY id DESC) pu
WHERE m.rn=1
  -- Exclude archived cancellations/no-shows from the DAILY calendar's
  -- master-only Unassigned fallback, even when master.res_status is stale.
  -- Do not alter the existing payment-based calendar or room-conflict checks.
  AND NOT EXISTS
      (SELECT 1 FROM dbo.CancelledReservationsTB c
       WHERE c.hotel_id=@hotel AND c.reg_id=m.reg_id)
  AND NOT EXISTS
      (SELECT 1 FROM dbo.NoShowTB ns
       WHERE ns.hotel_id=@hotel AND ns.reg_id=m.reg_id)
  AND NOT EXISTS
      (SELECT 1 FROM dbo.payments p
       WHERE p.hotel_id=@hotel AND p.reg_id=m.reg_id
         AND LTRIM(RTRIM(ISNULL(p.descr,'')))='Room Rent')
ORDER BY m.arrival,m.reg_id OPTION (MAXDOP 1);";

        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, cn) { CommandTimeout = 25 };
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@userId", SqlDbType.VarChar, 100).Value = userId;
        cmd.Parameters.Add("@isCouncil", SqlDbType.Bit).Value = isCouncil;
        cmd.Parameters.Add("@hotelToday", SqlDbType.Date).Value = hotelToday;
        cmd.Parameters.Add("@hotelNow", SqlDbType.DateTime2).Value = hotelNow;
        cmd.Parameters.Add("@viewStart", SqlDbType.Date).Value = start;
        cmd.Parameters.Add("@viewEnd", SqlDbType.Date).Value = end;

        await using var rd = await cmd.ExecuteReaderAsync(ct);

        while (await rd.ReadAsync(ct))
        {
            categories.Add(new FrontDeskCategoryDto
            {
                Id = S(rd, "localcategoryid"),
                Name = S(rd, "description"),
                BaseRate = M(rd, "base_rate"),
                TotalRooms = I(rd, "no_of_rooms"),
                Occupied = I(rd, "Occupied"),
                Dirty = I(rd, "Dirty"),
                Available = I(rd, "Available"),
                NotBooked = I(rd, "NotBooked"),
                Blocked = I(rd, "Blocked")
            });
        }

        if (await rd.NextResultAsync(ct))
        {
            while (await rd.ReadAsync(ct))
            {
                var raw = S(rd, "room_status");
                // Current payments/blocks still determine occupancy. The stored
                // checkout/dirty flag is only a separate cleanliness indicator.
                var dirty = IsDirtyRoomStatus(raw);
                var (roomStatus, roomStatusNote) = GetCurrentRoomStatus(
                    B(rd, "HasCurrentBlock"), S(rd, "CurrentBlockReason"), S(rd, "LiveStatus"), dirty);
                var showDirty = dirty && (roomStatus is "Vacant Dirty" or "Reserved");
                var roomReason = S(rd, "RoomReason").Trim();
                // Housekeeping stores its room description (including "Need Maintenance: ...")
                // in RoomsTB.reason. Show the saved text for every dirty room, not just maintenance.
                // Keep the live status and active block reason unchanged.
                if (showDirty && !string.IsNullOrWhiteSpace(roomReason))
                    roomStatusNote = roomReason;
                // Preserve the legacy Condition data for the month-wise calendar.
                var condition = raw.Equals("NotClean", StringComparison.OrdinalIgnoreCase) ||
                                raw.Equals("CheckOut", StringComparison.OrdinalIgnoreCase) ||
                                raw.Equals("Dirty", StringComparison.OrdinalIgnoreCase)
                    ? "Dirty"
                    : raw.Equals("Blocked", StringComparison.OrdinalIgnoreCase) ? "Blocked" : "Clean";

                rooms.Add(new FrontDeskRoomDto
                {
                    RoomNo = S(rd, "room_no"),
                    CategoryName = S(rd, "room_category"),
                    CategoryId = S(rd, "localcategoryid"),
                    Condition = condition,
                    RoomStatus = roomStatus,
                    RoomStatusNote = roomStatusNote,
                    HousekeepingStatus = showDirty ? "Vacant Dirty" : string.Empty,
                    CurrentStayArrival = D(rd, "CurrentStayArrival"),
                    CurrentStayDeparture = D(rd, "CurrentStayDeparture"),
                    DirtyDate = condition == "Dirty" ? hotelToday : null,
                    IsAssignedToCouncil = B(rd, "IsAssignedToCouncil"),
                    CouncilAssignmentStartDate = D(rd, "CouncilAssignmentStartDate"),
                    CouncilAssignmentEndDate = D(rd, "CouncilAssignmentEndDate")
                });
            }
        }

        var permissions = await GetPermissionsAsync(hotelId, userId, role, ct);
        // Card metadata uses the existing payment and reservation-view grants,
        // independent of whether the hotel has an online payment gateway configured.
        var cardScope = await FrontDeskCalendarActionScope.LoadAsync(_connectionString, hotelId, userId, ct);
        var canViewVcc = !isCouncil && cardScope.Allows("vcPayment") && cardScope.Allows("ReservationViewDetails");
        permissions.Actions["DragAfterCheckOut"] = await CanDragAfterCheckOutAsync(hotelId, userId, ct);
        // Staff calendar refresh must carry effective payment availability, not just
        // raw action grants. Keep legacy account payload behaviour unchanged.
        if (permissions.StaffOnly)
        {
            var paymentCapabilities = await GetPaymentCapabilitiesAsync(hotelId, ct);
            permissions.CanOnlineCardPayment &= paymentCapabilities.StripeConfigured;
            permissions.CanPdqPayment &= paymentCapabilities.StripeConfigured || paymentCapabilities.CloverConfigured;
        }

        if (await rd.NextResultAsync(ct))
        {
            while (await rd.ReadAsync(ct))
            {
                var arrival = D(rd, "ArrivalDate");
                var departure = D(rd, "DepartureDate");
                if (!arrival.HasValue || !departure.HasValue) continue;
                var actualCheckout = D(rd, "actual_checkout_date");
                var isCheckedOut = IsCheckedOutStatus(S(rd,"res_status"));
                var sameDayCheckout = isCheckedOut && actualCheckout.HasValue &&
                                     actualCheckout.Value.Date == arrival.Value.Date;
                if (departure <= arrival && !sameDayCheckout) continue;

                var regId = S(rd, "reg_id");
                var paymentId = I(rd, "PaymentId");
                var roomNo = S(rd, "room_no");
                var roomGuest = S(rd, "room_guest_name");
                var masterName = S(rd, "master_name");
                var statusRaw = S(rd, "res_status");
                var statusCode = LegacyStatusCode(statusRaw);
                if (statusCode == "P")
                {
                    var expiryRaw = S(rd, "expirydate");
                    if (!string.IsNullOrWhiteSpace(expiryRaw) &&
                        TryParseProvisionalDeadline(expiryRaw, out var expiryDate) &&
                        expiryDate <= hotelNow)
                    {
                        continue;
                    }
                }

                var total = M(rd, "grand_total");
                var paid = M(rd, "paid_amount");
                var balance = M(rd, "remaining_amount");
                var adults = I(rd, "room_adults");
                var children = I(rd, "room_children");
                var infants = I(rd, "room_infants");
                if (adults + children + infants <= 0)
                {
                    adults = I(rd, "master_adults");
                    children = I(rd, "master_children");
                }

                bookings.Add(new FrontDeskBookingDto
                {
                    Id = paymentId > 0 ? $"P{paymentId}" : $"R{regId}",
                    RegId = regId,
                    PaymentId = paymentId,
                    VisitId = FirstNonEmpty(S(rd, "visit_id"), S(rd, "master_visit_id")),
                    BookId = S(rd, "Bookid"),
                    // A guest name saved against this specific room/payment row takes priority.
                    // Only fall back to the reservation/base-table guest when no room guest was set.
                    GuestName = string.IsNullOrWhiteSpace(roomGuest) ? masterName : roomGuest,
                    Phone = S(rd, "PhoneNo"),
                    RoomNo = roomNo.Equals("UNASSIGNED", StringComparison.OrdinalIgnoreCase) ? string.Empty : roomNo,
                    CategoryName = S(rd, "room_category"),
                    CategoryId = S(rd, "localcategoryid"),
                    Arrival = arrival.Value,
                    Departure = departure.Value,
                    ActualCheckoutDate = isCheckedOut ? actualCheckout : null,
                    IsSameDayCheckout = sameDayCheckout,
                    Status = DisplayStatus(statusRaw, arrival.Value, hotelToday),
                    StatusCode = statusCode,
                    ProvisionalExpiry = statusCode == "P" && TryParseProvisionalDeadline(S(rd, "expirydate"), out var deadline) ? deadline : null,
                    Source = S(rd, "Agency"),
                    PlanName = S(rd, "planname"),
                    Rate = M(rd, "row_rate"),
                    Gst = M(rd, "row_gst"),
                    Bed = M(rd, "row_bed"),
                    RowDiscount = M(rd, "row_discount"),
                    Total = total,
                    Paid = paid,
                    Balance = balance,
                    Discount = M(rd, "discount"),
                    PaymentStatus = LegacyPaymentStatus(total, paid, balance),
                    ChannexBookingId = S(rd, "booking_id"),
                    IsVirtualCard = B(rd, "is_virtual"),
                    ShowAutoPay = B(rd, "is_virtual") && !string.IsNullOrWhiteSpace(S(rd, "booking_id")) &&
                                  !S(rd, "booking_id").Equals("N/A", StringComparison.OrdinalIgnoreCase) && balance > 0.005m,
                    CreatedRole = S(rd, "createdRole"),
                    CreatedByUserId = S(rd, "created_user_id"),
                    Adults = adults,
                    Children = children,
                    Infants = infants,
                    CanDrag = permissions.CanDragDrop && !IsCancelledStatus(statusRaw)
                        && (!isCheckedOut || permissions.Actions.GetValueOrDefault("DragAfterCheckOut")),
                    CanResize = permissions.CanExtendShrink && !IsClosedStatus(statusRaw)
                });
            }
        }

        if (await rd.NextResultAsync(ct))
        {
            while (await rd.ReadAsync(ct))
            {
                var blockStart = D(rd, "BlockStartDate");
                var blockEnd = D(rd, "BlockEndDate");
                if (!blockStart.HasValue || !blockEnd.HasValue) continue;
                var reason = S(rd, "Reason");
                var note = S(rd, "Note");
                blocks.Add(new FrontDeskBlockDto
                {
                    BlockId = I(rd, "BlockID"),
                    RoomNo = S(rd, "RoomNo"),
                    CategoryId = S(rd, "localcategoryid"),
                    CategoryName = S(rd, "room_category"),
                    StartDate = blockStart.Value.Date,
                    EndDate = blockEnd.Value.Date.AddDays(1),
                    Reason = reason,
                    Kind = reason.Contains("maintenance", StringComparison.OrdinalIgnoreCase) ||
                           note.Contains("maintenance", StringComparison.OrdinalIgnoreCase)
                        ? "Maintenance" : "Room Block"
                });
            }
        }

        // Fifth result set is a read-only fallback; it never changes payment rows.
        // A missing/unknown category is rendered as a virtual category, not a
        // physical room.  This path applies only to the DAILY calendar service.
        if (await rd.NextResultAsync(ct))
        {
            var categoryByName = new Dictionary<string, FrontDeskCategoryDto>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in categories)
                categoryByName.TryAdd(c.Name.Trim(), c);
            while (await rd.ReadAsync(ct))
            {
                var arrival = D(rd, "arrival");
                var departure = D(rd, "departure");
                if (!arrival.HasValue || !departure.HasValue || departure <= arrival) continue;
                var status = S(rd, "res_status");
                if (LegacyStatusCode(status) == "P" &&
                    TryParseProvisionalDeadline(S(rd, "expirydate"), out var expiry) && expiry <= hotelNow)
                    continue;

                var sourceCategory = S(rd, "room_category").Trim();
                var categoryName = sourceCategory.Length == 0 ? "Unknown" : sourceCategory;
                if (!categoryByName.TryGetValue(categoryName, out var category))
                {
                    // Use a deterministic virtual identifier; never pretend this
                    // orphan category exists in dbo.create_room.
                    var virtualId = "__MASTER_" + Convert.ToHexString(
                        SHA256.HashData(Encoding.UTF8.GetBytes(categoryName.ToUpperInvariant())))[..16];
                    category = new FrontDeskCategoryDto { Id = virtualId, Name = categoryName };
                    categories.Add(category);
                    categoryByName[categoryName] = category;
                }

                var total = M(rd, "grand_total");
                var paid = M(rd, "paid_amount");
                bookings.Add(new FrontDeskBookingDto
                {
                    Id = "M" + S(rd, "reg_id"),
                    RegId = S(rd, "reg_id"),
                    PaymentId = 0,
                    IsMissingRoomRent = true,
                    MasterTotalAmount = M(rd, "master_total"),
                    ExpectedRooms = ParseExpectedRooms(S(rd,"room_count")),
                    VisitId = S(rd, "visit_id"),
                    BookId = S(rd, "book_id"),
                    GuestName = S(rd, "guest_name"),
                    Phone = S(rd, "phone"),
                    RoomNo = string.Empty,
                    CategoryId = category.Id,
                    CategoryName = categoryName,
                    Arrival = arrival.Value,
                    Departure = departure.Value,
                    Status = DisplayStatus(status, arrival.Value, hotelToday),
                    StatusCode = LegacyStatusCode(status),
                    ProvisionalExpiry = LegacyStatusCode(status) == "P" && TryParseProvisionalDeadline(S(rd, "expirydate"), out var masterDeadline) ? masterDeadline : null,
                    Source = S(rd, "agency"),
                    Total = total,
                    Paid = paid,
                    Balance = M(rd, "remaining_amount"),
                    PaymentStatus = LegacyPaymentStatus(total, paid, M(rd, "remaining_amount")),
                    ChannexBookingId = S(rd, "booking_id"),
                    Adults = I(rd, "adults"),
                    Children = I(rd, "children"),
                    CanDrag = permissions.CanDragDrop,
                    CanResize = false
                });
            }
        }

        // Finish the calendar reader before the batched corporate balance lookup.
        await rd.DisposeAsync();

        // Council rooms are already restricted by UserRoomAccess in the SQL above.
        // Filter after the master-only fallback so it cannot reintroduce empty categories.
        if (isCouncil)
        {
            var visibleCategoryIds = rooms
                .Where(r => !string.IsNullOrWhiteSpace(r.RoomNo) && !r.RoomNo.Equals("UNASSIGNED", StringComparison.OrdinalIgnoreCase))
                .Select(r => r.CategoryId)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            categories.RemoveAll(c => !visibleCategoryIds.Contains(c.Id));
            var visibleRoomNos = rooms.Select(r => r.RoomNo).ToHashSet(StringComparer.OrdinalIgnoreCase);
            bookings.RemoveAll(b => !visibleCategoryIds.Contains(b.CategoryId) ||
                (!string.IsNullOrWhiteSpace(b.RoomNo) && !visibleRoomNos.Contains(b.RoomNo)));
            blocks.RemoveAll(b => !visibleCategoryIds.Contains(b.CategoryId) || !visibleRoomNos.Contains(b.RoomNo));
        }

        // Match the legacy WebForms calendar indicators without putting either
        // lookup into the main calendar SQL. Keeping them isolated means an old
        // or optional indicator table can never stop the calendar itself loading.
        // Both lookups are reservation-level, so every room bar for the same
        // reservation receives the same marker.
        var visibleRegIds = bookings
            .Select(x => NormalizeRegId(x.RegId))
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (visibleRegIds.Count > 0)
        {
            var companyDebts = await CompanyLedgerPayments.DebtsAsync(cn, hotelId, visibleRegIds, ct);
            var virtualCards = canViewVcc
                ? await LoadVirtualCardSummariesAsync(_connectionString, hotelId, visibleRegIds, ct)
                : new Dictionary<string, FrontDeskVirtualCardDto>(StringComparer.OrdinalIgnoreCase);
            var notesByRegId = await LoadNotebookDetailsAsync(hotelId, visibleRegIds, ct);
            var roomChangedRegIds = await LoadRoomChangedIndicatorRegIdsAsync(hotelId, visibleRegIds, ct);
            var restaurantPendingRegIds = await LoadRestaurantPendingRegIdsAsync(hotelId, ct);

            foreach (var booking in bookings)
            {
                var normalizedRegId = NormalizeRegId(booking.RegId);
                // A credit checkout closes the guest folio without receiving money.
                // Every room bar must use the actual remaining company debt instead.
                if (companyDebts.TryGetValue(normalizedRegId, out var debt))
                {
                    booking.PaymentStatus = debt.CalendarPaymentStatus;
                    booking.Balance = debt.NeedsPaymentReview ? 0m : Math.Max(0m, debt.Outstanding);
                    if (!debt.NeedsPaymentReview && debt.TotalReceived.HasValue)
                        booking.Paid = debt.TotalReceived.Value;
                    booking.ShowAutoPay = false;
                }
                booking.VirtualCard = virtualCards.TryGetValue(normalizedRegId, out var vcc) ? vcc : null;
                booking.FrontDeskNotes = notesByRegId.TryGetValue(normalizedRegId, out var notes) ? notes : string.Empty;
                booking.HasNote = !string.IsNullOrWhiteSpace(booking.FrontDeskNotes);
                booking.HasRoomChange = roomChangedRegIds.Contains(normalizedRegId);
                booking.HasRestaurantPendingBill = restaurantPendingRegIds.Contains(normalizedRegId);
            }
        }

        var fridaySaturdayWeekend = await HotelWeekendPermission.IsFridaySaturdayAsync(
            _connectionString, hotelId, ct);

        // UNASSIGNED is a virtual lane per category. It is intentionally not returned as a physical room.
        return new FrontDeskCalendarPayload
        {
            StartDate = start,
            EndDate = end,
            HotelToday = hotelToday,
            FridaySaturdayWeekend = fridaySaturdayWeekend,
            ViewDays = days,
            CurrencySymbol = await GetCurrencySymbolAsync(hotelId, ct),
            Categories = categories,
            Rooms = rooms,
            Bookings = bookings,
            Blocks = blocks,
            Permissions = permissions
        };
    }

    // Legacy FrontDeskCalender.aspx: restaurant-enabled reservations blink while
    // POSstockout.bill_status = 1. Keep this optional lookup isolated so a
    // restaurant table issue never prevents other calendar information loading.
    private async Task<HashSet<string>> LoadRestaurantPendingRegIdsAsync(string hotelId, CancellationToken ct)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            await using var cn = new SqlConnection(_connectionString);
            await cn.OpenAsync(ct);
            await using var cmd = new SqlCommand(@"
SELECT DISTINCT LTRIM(RTRIM(CONVERT(varchar(100),pos.regid))) AS regid
FROM dbo.POSstockout pos WITH (READPAST)
WHERE pos.hotel_id=@hotel AND pos.bill_status=1
  AND NULLIF(LTRIM(RTRIM(CONVERT(varchar(100),pos.regid))),'') IS NOT NULL
  AND EXISTS (SELECT 1 FROM dbo.HotelsSignUpTB hs WITH (READPAST)
              WHERE hs.hotel_id=@hotel AND ISNULL(hs.isResturant,0)=1);", cn);
            cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var regId = NormalizeRegId(reader.GetString(0));
                if (!string.IsNullOrWhiteSpace(regId)) result.Add(regId);
            }
        }
        catch (SqlException ex)
        {
            _logger.Error(ex, "Restaurant pending-bill indicator unavailable for {HotelId}", hotelId);
        }
        return result;
    }

    public async Task<FrontDeskBookingDetailsDto?> GetBookingDetailsAsync(
        string hotelId, string regId, int paymentId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(regId)) return null;

        const string sql = @"
SET NOCOUNT ON;
;WITH G AS
(
    SELECT TOP (1) * FROM dbo.GuestInformationLogTB WITH (READPAST)
    WHERE hotel_id=@hotel AND reg_id=@reg ORDER BY id DESC
),
N AS
(
    SELECT TOP (1) * FROM dbo.NewReservationsTB WITH (READPAST)
    WHERE hotel_id=@hotel AND reg_id=@reg ORDER BY id DESC
)
SELECT TOP (1)
    p.ID AS PaymentId,
    p.reg_id,
    ISNULL(CONVERT(varchar(100),G.visit_id),'') AS visit_id,
    CASE
        WHEN NULLIF(LTRIM(RTRIM(ISNULL(p.guestname,''))), '') IS NOT NULL
            THEN LTRIM(RTRIM(p.guestname))
        ELSE LTRIM(RTRIM(CONCAT(ISNULL(G.GuestName,N.GuestName),' ',ISNULL(G.LastName,N.LastName))))
    END AS guest_name,
    ISNULL(G.PhoneNo,N.PhoneNo) AS PhoneNo,
    ISNULL(G.Email,N.Email) AS Email,
    ISNULL(G.Bookid,N.Bookid) AS Bookid,
    ISNULL(p.room_no,'') AS room_no,
    ISNULL(p.[Type],'') AS room_category,
    ISNULL(CONVERT(varchar(100),cr.localcategoryid),'') AS localcategoryid,
    ISNULL(p.res_status,'') AS res_status,
    COALESCE(TRY_CONVERT(date,p.ArrivalDate,110),TRY_CONVERT(date,p.ArrivalDate,23),TRY_CONVERT(date,p.ArrivalDate,103),TRY_CONVERT(date,p.ArrivalDate)) AS ArrivalDate,
    COALESCE(TRY_CONVERT(date,p.DepartureDate,110),TRY_CONVERT(date,p.DepartureDate,23),TRY_CONVERT(date,p.DepartureDate,103),TRY_CONVERT(date,p.DepartureDate)) AS DepartureDate,
    ISNULL(p.rateplanname,'') AS planname,
    ISNULL(G.Agency,N.Agency) AS Agency,
    CASE WHEN ISNULL(p.room_adults,0)+ISNULL(p.room_children,0)+ISNULL(p.room_infants,0)>0 THEN ISNULL(p.room_adults,0)
         ELSE ISNULL(TRY_CONVERT(int,G.NumberOfAdults),ISNULL(TRY_CONVERT(int,N.number_of_adult),0)) END AS adults,
    CASE WHEN ISNULL(p.room_adults,0)+ISNULL(p.room_children,0)+ISNULL(p.room_infants,0)>0 THEN ISNULL(p.room_children,0)
         ELSE ISNULL(TRY_CONVERT(int,G.NumberOfMinors),ISNULL(TRY_CONVERT(int,N.number_of_minor),0)) END AS children,
    ISNULL(p.room_infants,0) AS infants,
    ISNULL(TRY_CONVERT(decimal(18,2),U.grand_total),0) AS total,
    ISNULL(TRY_CONVERT(decimal(18,2),U.discount),0) AS discount,
    ISNULL(TRY_CONVERT(decimal(18,2),U.paid_amount),0) AS paid,
    ISNULL(TRY_CONVERT(decimal(18,2),U.remaining_amount),0) AS balance,
    ISNULL(Sec.security_balance,0) AS room_security,
    ISNULL(G.notes,N.notes) AS notes,
    ISNULL(G.booking_id,N.booking_id) AS booking_id,
    ISNULL(G.is_virtual,N.is_virtual) AS is_virtual,
    ISNULL(G.createdat,N.createdat) AS created_at,
    COALESCE(CONVERT(varchar(19),dl.deadline_at,120),NULLIF(CONVERT(varchar(50),G.expirydate),''),NULLIF(CONVERT(varchar(50),N.expirydate),''),'') AS expirydate,
    ISNULL(GN.description,'') AS fdo_notes
FROM dbo.payments p WITH (READPAST)
LEFT JOIN dbo.ProvisionalReservationDeadlines dl ON dl.hotel_id=p.hotel_id AND dl.reg_id=p.reg_id
LEFT JOIN G ON 1=1
LEFT JOIN N ON 1=1
LEFT JOIN dbo.create_room cr WITH (READPAST)
  ON cr.hotel_id=p.hotel_id AND cr.description=p.[Type] AND LTRIM(RTRIM(ISNULL(cr.category,'')))='Room Rent'
OUTER APPLY
(
    SELECT TOP (1) pu.grand_total,pu.discount,pu.paid_amount,pu.remaining_amount
    FROM dbo.PaymentsUpdateTB pu WITH (READPAST)
    WHERE pu.hotel_id=p.hotel_id AND pu.reg_id=p.reg_id ORDER BY pu.id DESC
) U
OUTER APPLY
(
    SELECT CAST(ISNULL(SUM(ISNULL(TRY_CONVERT(decimal(18,2),rs.security),0)),0) AS decimal(18,2)) AS security_balance
    FROM dbo.RoomSecurityTB rs WITH (READPAST)
    WHERE rs.hotel_id=p.hotel_id AND rs.reg_id=p.reg_id
) Sec
LEFT JOIN dbo.GuestNoteBook GN WITH (READPAST) ON GN.hotel_id=p.hotel_id AND GN.reg_id=p.reg_id
WHERE p.hotel_id=@hotel AND p.reg_id=@reg AND LTRIM(RTRIM(ISNULL(p.descr,'')))='Room Rent'
  AND (@paymentId<=0 OR p.ID=@paymentId)
ORDER BY CASE WHEN p.ID=@paymentId THEN 0 ELSE 1 END,p.ID DESC;

SELECT *
FROM dbo.PaymentsLogTB WITH (READPAST)
WHERE hotel_id=@hotel AND reg_id=@reg
ORDER BY id DESC;";

        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, cn) { CommandTimeout = 15 };
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@reg", SqlDbType.VarChar, 100).Value = NormalizeRegId(regId);
        cmd.Parameters.Add("@paymentId", SqlDbType.Int).Value = paymentId;
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        if (!await rd.ReadAsync(ct)) return null;

        var arrival = D(rd, "ArrivalDate") ?? _hotelClock.GetHotelToday(hotelId);
        var departure = D(rd, "DepartureDate") ?? arrival.AddDays(1);
        var details = new FrontDeskBookingDetailsDto
        {
            RegId = S(rd, "reg_id"),
            PaymentId = I(rd, "PaymentId"),
            VisitId = S(rd, "visit_id"),
            GuestName = S(rd, "guest_name"),
            Phone = S(rd, "PhoneNo"),
            Email = S(rd, "Email"),
            BookingNo = S(rd, "Bookid"),
            RoomNo = S(rd, "room_no").Equals("UNASSIGNED", StringComparison.OrdinalIgnoreCase) ? string.Empty : S(rd, "room_no"),
            CategoryName = S(rd, "room_category"),
            CategoryId = S(rd, "localcategoryid"),
            Status = DisplayStatus(S(rd, "res_status"), arrival, _hotelClock.GetHotelToday(hotelId)),
            CreatedAt = DTime(rd, "created_at"),
            ProvisionalExpiry = LegacyStatusCode(S(rd, "res_status")) == "P" && TryParseProvisionalDeadline(S(rd, "expirydate"), out var detailsDeadline) ? detailsDeadline : null,
            Arrival = arrival,
            Departure = departure,
            Nights = Math.Max(1, (departure.Date - arrival.Date).Days),
            Adults = I(rd, "adults"),
            Children = I(rd, "children"),
            Infants = I(rd, "infants"),
            Source = S(rd, "Agency"),
            PlanName = S(rd, "planname"),
            Total = M(rd, "total"),
            Discount = M(rd, "discount"),
            Paid = M(rd, "paid"),
            Balance = M(rd, "balance"),
            RoomSecurity = Math.Max(0m, M(rd, "room_security")),
            Notes = S(rd, "notes"),
            FrontDeskNotes = S(rd, "fdo_notes"),
            ChannexBookingId = S(rd, "booking_id"),
            IsVirtualCard = B(rd, "is_virtual")
        };
        details.ShowChannexChat = !string.IsNullOrWhiteSpace(details.ChannexBookingId) &&
                                  !details.ChannexBookingId.Equals("N/A", StringComparison.OrdinalIgnoreCase);
        // Match the WebForms Auto Payment visibility rule as closely as the
        // MVC detail query can: a real booking id, a virtual card, and money due.
        details.ShowAutoPay = details.ShowChannexChat && details.IsVirtualCard && details.Balance > 0.005m;

        var allLogs = new List<FrontDeskPaymentLogDto>();
        if (await rd.NextResultAsync(ct))
        {
            while (await rd.ReadAsync(ct))
            {
                var paymentIdText = S(rd, "PaymentId");
                var chargeIdText = S(rd, "chargeid");
                allLogs.Add(new FrontDeskPaymentLogDto
                {
                    Id = I(rd, "id"),
                    Date = DTime(rd, "currentdate"),
                    Amount = M(rd, "paid_amount"),
                    Method = S(rd, "payment_method"),
                    Reference = !string.IsNullOrWhiteSpace(paymentIdText) ? paymentIdText : chargeIdText,
                    ReceiptUrl = S(rd, "receipturl"),
                    EntryName = S(rd, "name"),
                    PaymentId = paymentIdText,
                    ChargeId = chargeIdText,
                    RefundId = S(rd, "RefundId"),
                    ExternalRefundId = S(rd, "externalrefundid")
                });
            }
        }

        // Match the Check-In payment log rules: refund rows are negative and are
        // linked to the original payment by externalrefundid whenever available.
        var refundRows = allLogs.Where(x => x.Amount < 0m).ToArray();
        foreach (var row in allLogs)
        {
            if (row.Amount <= 0m)
            {
                row.CanRefund = false;
                row.RemainingRefundable = 0m;
                continue;
            }

            // Every positive payment can have a refundable balance. Provider-backed
            // card/PDQ payments are refunded through their provider by CheckInService;
            // manual methods such as Cash, Bank Transfer, Cheque, etc. are refunded
            // locally in the PMS and therefore do not require PaymentId/chargeid.
            var targetId = row.Id.ToString(CultureInfo.InvariantCulture);
            var hasExplicitLink = false;
            decimal alreadyRefunded = 0m;

            foreach (var refund in refundRows)
            {
                if (refund.Id == row.Id) continue;
                if (!string.Equals(
                        (refund.ExternalRefundId ?? string.Empty).Trim(),
                        targetId,
                        StringComparison.OrdinalIgnoreCase))
                    continue;

                hasExplicitLink = true;
                alreadyRefunded += Math.Abs(refund.Amount);
            }

            if (!hasExplicitLink)
            {
                alreadyRefunded = 0m;
                foreach (var refund in refundRows)
                {
                    if (refund.Id == row.Id) continue;
                    // Legacy fallback is safe only for provider-backed payments.
                    // Manual payments (Cash, Bank Transfer, Cheque, etc.) do not
                    // have PaymentId/ChargeId, so a generic RefundId must NOT be
                    // allowed to consume every manual payment on the reservation.
                    // New/manual refunds are linked exactly through externalrefundid.
                    var matches =
                        (!string.IsNullOrWhiteSpace(row.PaymentId) &&
                         string.Equals(refund.PaymentId, row.PaymentId, StringComparison.OrdinalIgnoreCase)) ||
                        (!string.IsNullOrWhiteSpace(row.ChargeId) &&
                         string.Equals(refund.ChargeId, row.ChargeId, StringComparison.OrdinalIgnoreCase));

                    if (matches) alreadyRefunded += Math.Abs(refund.Amount);
                }
            }

            row.RemainingRefundable =
                Math.Max(0m, Math.Abs(row.Amount) - alreadyRefunded);
            row.CanRefund = row.RemainingRefundable > 0.005m;
        }

        await rd.DisposeAsync();
        // A transferred guest is already checked out. The payment drawer can
        // collect the actual unpaid company balance, including legacy receipts.
        var companyDebt=await CompanyLedgerPayments.DebtAsync(cn,null,hotelId,NormalizeRegId(details.RegId),ct);
        if(companyDebt!=null)
        {
            details.PaymentReviewRequired=companyDebt.NeedsPaymentReview;
            details.Balance=companyDebt.NeedsPaymentReview?0m:Math.Max(0m,companyDebt.Outstanding);
            if(!companyDebt.NeedsPaymentReview && companyDebt.TotalReceived.HasValue)
                details.Paid=companyDebt.TotalReceived.Value;
            // Never automatically charge a guest's stored card for a corporate debt.
            // Staff may use the existing manual payment or explicit online/PDQ option.
            details.ShowAutoPay=false;
        }
        // Older releases added positive delta rows for corrections. Keep those
        // ledger rows visible until an authorised in-place edit consolidates them.
        // In-place editing changes the original amount; do not display stale
        // new_effective_amount from an older audit record.
        try
        {
            await using var schema = new SqlCommand(
                "SELECT CASE WHEN OBJECT_ID('dbo.PaymentAdjustmentAuditTB','U') IS NOT NULL THEN 1 ELSE 0 END;", cn);
            if (Convert.ToInt32(await schema.ExecuteScalarAsync(ct) ?? 0, CultureInfo.InvariantCulture) == 1)
            {
                await using var audit = new SqlCommand(@"
SELECT original_payment_log_id, added_payment_log_id, correction_type
FROM dbo.PaymentAdjustmentAuditTB
WHERE hotel_id=@hotel AND reg_id=@reg ORDER BY id ASC;", cn);
                audit.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                audit.Parameters.Add("@reg", SqlDbType.VarChar, 100).Value = NormalizeRegId(regId);
                await using var corrections = await audit.ExecuteReaderAsync(ct);
                var byLogId = allLogs.ToDictionary(x => x.Id);
                while (await corrections.ReadAsync(ct))
                {
                    if (!corrections.GetString(2).Equals("INCREASE", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!byLogId.TryGetValue(corrections.GetInt32(1), out var added)) continue;
                    added.IsCorrection = true;
                    if (!corrections.IsDBNull(0) && added.Amount > 0m
                        && byLogId.TryGetValue(corrections.GetInt32(0), out var original))
                        original.CurrentAdjustedAmount += added.Amount;
                }
            }
        }
        catch (SqlException ex)
        {
            _logger.Debug(ex, "Calendar historical payment correction metadata unavailable.");
        }
        foreach (var payment in allLogs)
        {
            // CurrentAdjustedAmount accumulates any still-active legacy deltas.
            payment.CurrentAdjustedAmount += payment.Amount;
            payment.CanAdjust = !payment.IsCorrection && payment.Amount > 0m
                && string.IsNullOrWhiteSpace(payment.PaymentId)
                && string.IsNullOrWhiteSpace(payment.ChargeId)
                && string.IsNullOrWhiteSpace(payment.RefundId)
                && string.IsNullOrWhiteSpace(payment.ExternalRefundId)
                && string.IsNullOrWhiteSpace(payment.ReceiptUrl)
                && payment.RemainingRefundable >= payment.Amount - 0.005m
                && !payment.EntryName.Equals("Security Deduction", StringComparison.OrdinalIgnoreCase)
                && !payment.EntryName.Equals("Payment Adjustment", StringComparison.OrdinalIgnoreCase)
                && !payment.EntryName.Equals("Refund", StringComparison.OrdinalIgnoreCase);
        }
        // Keep the drawer compact while refund calculations consider the complete history.
        details.Payments = allLogs.Where(x => !(x.IsCorrection && x.Amount == 0m)).Take(30).ToList();
        details.CanDeleteRoomSegment = !IsClosedStatus(details.Status) &&
            await HasOtherRoomSegmentAsync(cn, null, hotelId, details.RegId,
                details.PaymentId, details.RoomNo, ct);
        return details;
    }

    // A room segment is removable only if another row for the same room/reg exists
    // with different stay dates. Never rely on a room number alone to identify it.
    private static async Task<bool> HasOtherRoomSegmentAsync(
        SqlConnection cn, SqlTransaction? tx, string hotelId, string regId,
        int paymentId, string roomNo, CancellationToken ct)
    {
        if (paymentId <= 0 || string.IsNullOrWhiteSpace(roomNo)) return false;
        await using var cmd = new SqlCommand(@"
SELECT TOP (1) 1
FROM dbo.payments currentRow
JOIN dbo.payments other ON other.hotel_id=currentRow.hotel_id
  AND other.reg_id=currentRow.reg_id
  AND LTRIM(RTRIM(ISNULL(other.room_no,'')))=LTRIM(RTRIM(ISNULL(currentRow.room_no,'')))
  AND other.ID<>currentRow.ID
  AND LTRIM(RTRIM(ISNULL(other.descr,'')))='Room Rent'
WHERE currentRow.hotel_id=@hotel AND currentRow.reg_id=@reg AND currentRow.ID=@id
  AND LTRIM(RTRIM(ISNULL(currentRow.descr,'')))='Room Rent'
  AND LTRIM(RTRIM(ISNULL(currentRow.room_no,'')))=@room
  AND (
    COALESCE(TRY_CONVERT(date,other.ArrivalDate,110),TRY_CONVERT(date,other.ArrivalDate,23),TRY_CONVERT(date,other.ArrivalDate,103),TRY_CONVERT(date,other.ArrivalDate))
      <> COALESCE(TRY_CONVERT(date,currentRow.ArrivalDate,110),TRY_CONVERT(date,currentRow.ArrivalDate,23),TRY_CONVERT(date,currentRow.ArrivalDate,103),TRY_CONVERT(date,currentRow.ArrivalDate))
    OR COALESCE(TRY_CONVERT(date,other.DepartureDate,110),TRY_CONVERT(date,other.DepartureDate,23),TRY_CONVERT(date,other.DepartureDate,103),TRY_CONVERT(date,other.DepartureDate))
      <> COALESCE(TRY_CONVERT(date,currentRow.DepartureDate,110),TRY_CONVERT(date,currentRow.DepartureDate,23),TRY_CONVERT(date,currentRow.DepartureDate,103),TRY_CONVERT(date,currentRow.DepartureDate))
  );", cn, tx);
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@reg", SqlDbType.VarChar, 100).Value = NormalizeRegId(regId);
        cmd.Parameters.Add("@id", SqlDbType.Int).Value = paymentId;
        cmd.Parameters.Add("@room", SqlDbType.VarChar, 50).Value = roomNo.Trim();
        return await cmd.ExecuteScalarAsync(ct) != null;
    }

    public async Task<FrontDeskOperationResult> DeleteRoomSegmentAsync(
        string hotelId, string hotelName, string userId, string userName, string ip,
        string regId, int paymentId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(regId) || paymentId <= 0)
            return FrontDeskOperationResult.Fail("Select a valid room entry to remove.");
        string roomNo;
        await using (var cn = new SqlConnection(_connectionString))
        {
            await cn.OpenAsync(ct);
            await using var cmd = new SqlCommand(@"
SELECT TOP (1) ISNULL(room_no,'')
FROM dbo.payments
WHERE hotel_id=@hotel AND reg_id=@reg AND ID=@id
  AND LTRIM(RTRIM(ISNULL(descr,'')))='Room Rent';", cn);
            cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            cmd.Parameters.Add("@reg", SqlDbType.VarChar, 100).Value = NormalizeRegId(regId);
            cmd.Parameters.Add("@id", SqlDbType.Int).Value = paymentId;
            roomNo = Convert.ToString(await cmd.ExecuteScalarAsync(ct)) ?? string.Empty;
            if (!await HasOtherRoomSegmentAsync(cn, null, hotelId, regId, paymentId, roomNo, ct))
                return FrontDeskOperationResult.Fail("Delete Room is available only when this reservation has a separate date entry for the same room.");
        }
        var scope = await FrontDeskCalendarActionScope.LoadAsync(_connectionString, hotelId, userId, ct);
        if (!scope.IsLegacyAccount)
        {
            var booking = await GetBookingDetailsAsync(hotelId, regId, paymentId, ct);
            if (booking == null) return FrontDeskOperationResult.Fail("Booking not found.");
            var status = (booking.Status ?? "").Replace(" ", "").Replace("-", "").ToLowerInvariant();
            var key = IsCheckedOutStatus(booking.Status) ? "DeleteAfterCheckOut" :
                (status == "checkin" || status == "checkedin" || status == "inhouse" || status == "o") ? "DeleteAfterCheckIn" : "DeleteRoom";
            if (!scope.Allows(key)) return FrontDeskOperationResult.Fail("Delete room permission is required.");
        }
        // Use the existing transaction, reservation audit, permissions and charge totals.
        var result = await _checkInService.DeleteChargeAsync(
            hotelId, hotelName, userId, userName, ip, regId, paymentId, ct);
        return result.Success
            ? FrontDeskOperationResult.Ok("Selected room date entry removed.")
            : FrontDeskOperationResult.Fail(result.Message);
    }

    public async Task<FrontDeskGuestHistoryDto?> GetGuestHistoryAsync(
        string hotelId, string regId, CancellationToken ct = default)
    {
        const string sql = @"
DECLARE @email varchar(250),@phone varchar(100),@name varchar(300);
SELECT TOP (1)
    @email=ISNULL(Email,''),@phone=ISNULL(PhoneNo,''),
    @name=LTRIM(RTRIM(CONCAT(ISNULL(GuestName,''),' ',ISNULL(LastName,''))))
FROM dbo.GuestInformationLogTB WITH (READPAST)
WHERE hotel_id=@hotel AND reg_id=@reg ORDER BY id DESC;
IF ISNULL(@name,'')=''
SELECT TOP (1)
    @email=ISNULL(Email,''),@phone=ISNULL(PhoneNo,''),
    @name=LTRIM(RTRIM(CONCAT(ISNULL(GuestName,''),' ',ISNULL(LastName,''))))
FROM dbo.NewReservationsTB WITH (READPAST)
WHERE hotel_id=@hotel AND reg_id=@reg ORDER BY id DESC;
SELECT ISNULL(@name,'') guest_name,ISNULL(@email,'') email,ISNULL(@phone,'') phone;
SELECT TOP (50)
    p.reg_id,p.room_no,p.res_status,
    COALESCE(TRY_CONVERT(date,p.ArrivalDate,110),TRY_CONVERT(date,p.ArrivalDate,23),TRY_CONVERT(date,p.ArrivalDate)) ArrivalDate,
    COALESCE(TRY_CONVERT(date,p.DepartureDate,110),TRY_CONVERT(date,p.DepartureDate,23),TRY_CONVERT(date,p.DepartureDate)) DepartureDate
FROM dbo.payments p WITH (READPAST)
LEFT JOIN dbo.GuestInformationLogTB g WITH (READPAST) ON g.hotel_id=p.hotel_id AND g.reg_id=p.reg_id
LEFT JOIN dbo.NewReservationsTB n WITH (READPAST) ON n.hotel_id=p.hotel_id AND n.reg_id=p.reg_id
WHERE p.hotel_id=@hotel AND LTRIM(RTRIM(ISNULL(p.descr,'')))='Room Rent'
  AND ((@email<>'' AND (g.Email=@email OR n.Email=@email)) OR (@phone<>'' AND (g.PhoneNo=@phone OR n.PhoneNo=@phone)) OR p.reg_id=@reg)
ORDER BY COALESCE(TRY_CONVERT(date,p.ArrivalDate,110),TRY_CONVERT(date,p.ArrivalDate,23),TRY_CONVERT(date,p.ArrivalDate)) DESC,p.ID DESC;";

        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, cn) { CommandTimeout = 15 };
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@reg", SqlDbType.VarChar, 100).Value = NormalizeRegId(regId);
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        if (!await rd.ReadAsync(ct)) return null;
        var result = new FrontDeskGuestHistoryDto
        {
            GuestName = S(rd, "guest_name"), Email = S(rd, "email"), Phone = S(rd, "phone")
        };
        var stays = new List<FrontDeskGuestStayDto>();
        if (await rd.NextResultAsync(ct))
        {
            while (await rd.ReadAsync(ct))
            {
                stays.Add(new FrontDeskGuestStayDto
                {
                    RegId = S(rd, "reg_id"), RoomNo = S(rd, "room_no"), Status = S(rd, "res_status"),
                    Arrival = D(rd, "ArrivalDate"), Departure = D(rd, "DepartureDate")
                });
            }
        }
        result.Stays = stays;
        return result;
    }

    public async Task<FrontDeskOperationResult> SaveNoteAsync(
        string hotelId, string userId, string userName, string ip,
        FrontDeskNoteRequest request, CancellationToken ct = default)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.RegId)) return FrontDeskOperationResult.Fail("Reservation ID is required.");
        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(ct);
        try
        {
            await ReservationChangeAudit.CaptureBeforeAsync(cn, tx, hotelId, request.RegId, ct);
            await using (var cmd = new SqlCommand(@"
UPDATE dbo.GuestNoteBook SET description=@notes
WHERE hotel_id=@hotel AND reg_id=@reg;
IF @@ROWCOUNT=0
INSERT INTO dbo.GuestNoteBook(reg_id,description,hotel_id) VALUES(@reg,@notes,@hotel);", cn, tx))
            {
                cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                cmd.Parameters.Add("@reg", SqlDbType.VarChar, 100).Value = NormalizeRegId(request.RegId);
                cmd.Parameters.Add("@notes", SqlDbType.VarChar, 4000).Value = (request.Notes ?? string.Empty).Trim();
                await cmd.ExecuteNonQueryAsync(ct);
            }
            await InsertLogAsync(cn, tx, hotelId, userId, userName, ip, request.RegId, "NOTEBOOK", "Front desk notebook updated.", ct);
            await tx.CommitAsync(ct);
            return FrontDeskOperationResult.Ok("Notebook saved.");
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync(ct);
            _logger.Error(ex, "Calendar notebook save failed for {RegId}.", request.RegId);
            await _dbLogger.LogExceptionAsync(ex, "Front Desk Calendar", "Save Note", hotelId, userId, userName, ip, ct);
            return FrontDeskOperationResult.Fail("Unable to save notebook. " + ex.Message);
        }
    }

    private static bool IsDirtyRoomStatus(string rawStatus)
    {
        var key = (rawStatus ?? string.Empty).Trim().ToLowerInvariant().Replace(" ", "").Replace("-", "");
        return key is "checkout" or "notclean" or "notcleaned" or "dirty" or "vacantdirty";
    }

    private static (string Status, string Note) GetCurrentRoomStatus(
        bool hasCurrentBlock, string blockReason, string liveStatus, bool dirty)
    {
        // Occupancy is unchanged from V2. Only an otherwise vacant room may
        // receive the yellow checkout-dirty fill. Reserved rooms stay blue.
        if (hasCurrentBlock) return ("Blocked", (blockReason ?? string.Empty).Trim());
        if (liveStatus == "Occupied") return ("Occupied", "");
        if (liveStatus == "Reserved") return ("Reserved", "");
        if (dirty) return ("Vacant Dirty", "");
        return ("Vacant", "");
    }

    public async Task<FrontDeskOperationResult> MarkRoomCleanAsync(
        string hotelId, string userId, string userName, string ip,
        FrontDeskRoomCleanRequest request, CancellationToken ct = default)
    {
        EnsureSession(hotelId, userId);
        if (request == null || string.IsNullOrWhiteSpace(request.RoomNo) ||
            request.RoomNo.Trim().Equals("UNASSIGNED", StringComparison.OrdinalIgnoreCase))
            return FrontDeskOperationResult.Fail("A physical room number is required.");

        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(ct);
        // Use the existing RoomClean endpoint and its controller permission. Never
        // activate blocked/occupied rooms, and do not release unresolved maintenance.
        await using var cmd = new SqlCommand(@"
UPDATE r
SET room_status='Available',
    reason=CASE WHEN @resolveMaintenance=1 THEN N'' ELSE r.reason END
FROM dbo.RoomsTB r
CROSS APPLY (SELECT LOWER(REPLACE(REPLACE(LTRIM(RTRIM(ISNULL(CONVERT(nvarchar(50),r.room_status),N''))),N' ',N''),N'-',N'')) AS StatusKey,
                    CASE WHEN LOWER(LTRIM(RTRIM(ISNULL(CONVERT(nvarchar(4000),r.reason),N'')))) LIKE N'need maintenance%'
                         THEN 1 ELSE 0 END AS HasMaintenanceNote) currentStatus
WHERE r.Hotel_id=@hotel AND r.room_no=@room
  AND (
       (@resolveMaintenance=0 AND currentStatus.StatusKey IN ('notclean','notcleaned','checkout','dirty','vacantdirty') AND currentStatus.HasMaintenanceNote=0)
       OR
       (@resolveMaintenance=1 AND (
           currentStatus.StatusKey IN ('needmaintenance','maintenance')
           OR (currentStatus.StatusKey IN ('notclean','notcleaned','checkout','dirty','vacantdirty') AND currentStatus.HasMaintenanceNote=1)))
  )
  AND NOT EXISTS (
      SELECT 1 FROM dbo.payments p WITH (UPDLOCK,HOLDLOCK)
      WHERE p.hotel_id=r.Hotel_id AND LTRIM(RTRIM(p.room_no))=LTRIM(RTRIM(r.room_no))
        AND LTRIM(RTRIM(ISNULL(p.descr,'')))='Room Rent'
        AND LOWER(LTRIM(RTRIM(ISNULL(p.res_status,'')))) IN ('check in','checked in','checkin')
        AND COALESCE(TRY_CONVERT(date,p.ArrivalDate,110),TRY_CONVERT(date,p.ArrivalDate,23),TRY_CONVERT(date,p.ArrivalDate,103),TRY_CONVERT(date,p.ArrivalDate))<=@hotelToday
        AND COALESCE(TRY_CONVERT(date,p.DepartureDate,110),TRY_CONVERT(date,p.DepartureDate,23),TRY_CONVERT(date,p.DepartureDate,103),TRY_CONVERT(date,p.DepartureDate))>=@hotelToday
        AND (p.actual_checkout_date IS NULL OR TRY_CONVERT(date,p.actual_checkout_date)>@hotelToday)
        AND (EXISTS (SELECT 1 FROM dbo.GuestInformationLogTB g WHERE g.hotel_id=p.hotel_id AND g.reg_id=p.reg_id)
          OR EXISTS (SELECT 1 FROM dbo.NewReservationsTB n WHERE n.hotel_id=p.hotel_id AND n.reg_id=p.reg_id))
  )
  AND NOT EXISTS (
      SELECT 1 FROM dbo.RoomBlocksTB b WITH (UPDLOCK,HOLDLOCK)
      WHERE b.HotelID=r.Hotel_id AND LTRIM(RTRIM(b.RoomNo))=LTRIM(RTRIM(r.room_no)) AND ISNULL(b.IsActive,0)=1
        AND COALESCE(TRY_CONVERT(date,b.BlockStartDate,110),TRY_CONVERT(date,b.BlockStartDate,23),TRY_CONVERT(date,b.BlockStartDate))<=@hotelToday
        AND COALESCE(TRY_CONVERT(date,b.BlockEndDate,110),TRY_CONVERT(date,b.BlockEndDate,23),TRY_CONVERT(date,b.BlockEndDate))>=@hotelToday
  )
  AND (NOT EXISTS (SELECT 1 FROM dbo.Hms_accounts ha
                   WHERE CONVERT(varchar(100),ha.user_id)=@user AND LOWER(LTRIM(RTRIM(ISNULL(ha.role,''))))='council')
       OR EXISTS (SELECT 1 FROM dbo.UserRoomAccess a WHERE a.HotelId=r.Hotel_id AND a.RoomNo=r.room_no
                   AND CONVERT(varchar(100),a.UserId)=@user));", cn, tx);
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@room", SqlDbType.VarChar, 50).Value = request.RoomNo.Trim();
        cmd.Parameters.Add("@user", SqlDbType.VarChar, 100).Value = userId;
        cmd.Parameters.Add("@hotelToday", SqlDbType.Date).Value = _hotelClock.GetHotelToday(hotelId);
        cmd.Parameters.Add("@resolveMaintenance", SqlDbType.Bit).Value = request.ResolveMaintenance;
        var changed = await cmd.ExecuteNonQueryAsync(ct);
        if (changed == 0)
        {
            await tx.RollbackAsync(ct);
            return FrontDeskOperationResult.Fail("Room status has changed, the room is blocked, maintenance is unresolved, or you do not have room access. Refresh the calendar and check its current status.");
        }
        await InsertLogAsync(cn, tx, hotelId, userId, userName, ip, string.Empty, "ROOM CLEAN",
            request.ResolveMaintenance ? $"Room {request.RoomNo} maintenance resolved and marked Available." : $"Room {request.RoomNo} marked Available.", ct);
        await tx.CommitAsync(ct);
        return FrontDeskOperationResult.Ok($"Room {request.RoomNo} has been marked clean.");
    }

    public Task<FrontDeskOperationResult> BlockRoomAsync(
        string hotelId, string hotelName, string userId, string userName, string ip,
        FrontDeskRoomBlockRequest request, CancellationToken ct = default)
        => SaveBlockInternalAsync(hotelId, hotelName, userId, userName, ip, request, null, ct);

    public Task<FrontDeskOperationResult> UpdateBlockAsync(
        string hotelId, string hotelName, string userId, string userName, string ip,
        FrontDeskRoomBlockUpdateRequest request, CancellationToken ct = default)
        => SaveBlockInternalAsync(hotelId, hotelName, userId, userName, ip, request, request.BlockId, ct);

    public async Task<FrontDeskOperationResult> RemoveBlockAsync(
        string hotelId, string hotelName, string userId, string userName, string ip,
        FrontDeskBlockActionRequest request, CancellationToken ct = default)
    {
        if (request == null || request.BlockId <= 0) return FrontDeskOperationResult.Fail("Invalid room block.");
        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        DateTime? start = null, end = null;
        await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        try
        {
            await using (var read = new SqlCommand(@"
SELECT TOP (1)
 COALESCE(TRY_CONVERT(date,BlockStartDate,110),TRY_CONVERT(date,BlockStartDate,23),TRY_CONVERT(date,BlockStartDate)) S,
 COALESCE(TRY_CONVERT(date,BlockEndDate,110),TRY_CONVERT(date,BlockEndDate,23),TRY_CONVERT(date,BlockEndDate)) E
FROM dbo.RoomBlocksTB WITH (UPDLOCK,HOLDLOCK)
WHERE HotelID=@hotel AND BlockID=@id AND ISNULL(IsActive,0)=1;", cn, tx))
            {
                read.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                read.Parameters.Add("@id", SqlDbType.Int).Value = request.BlockId;
                await using var rd = await read.ExecuteReaderAsync(ct);
                if (await rd.ReadAsync(ct)) { start = D(rd, "S"); end = D(rd, "E"); }
            }
            if (!start.HasValue || !end.HasValue) return FrontDeskOperationResult.Fail("Room block was not found.");
            await using (var cmd = new SqlCommand("UPDATE dbo.RoomBlocksTB SET IsActive=0 WHERE HotelID=@hotel AND BlockID=@id;", cn, tx))
            {
                cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                cmd.Parameters.Add("@id", SqlDbType.Int).Value = request.BlockId;
                await cmd.ExecuteNonQueryAsync(ct);
            }
            await InsertLogAsync(cn, tx, hotelId, userId, userName, ip, string.Empty, "UNBLOCK ROOM", $"Room {request.RoomNo}, BlockID {request.BlockId}.", ct);
            await tx.CommitAsync(ct);
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync(ct);
            _logger.Error(ex, "Unable to remove room block {BlockId}.", request.BlockId);
            await _dbLogger.LogExceptionAsync(ex, "Front Desk Calendar", "Remove Room Block", hotelId, userId, userName, ip, ct);
            return FrontDeskOperationResult.Fail("Unable to remove room block. " + ex.Message);
        }
        QueueAvailability(hotelId, hotelName, userId, userName, ip, start!.Value, end!.Value, request.CategoryId);
        return FrontDeskOperationResult.Ok("Room block removed.");
    }

    public async Task<FrontDeskOperationResult> ActivateRoomFromTodayAsync(
        string hotelId, string hotelName, string userId, string userName, string ip,
        FrontDeskBlockActionRequest request, CancellationToken ct = default)
    {
        if (request == null || request.BlockId <= 0) return FrontDeskOperationResult.Fail("Invalid room block.");
        var today = _hotelClock.GetHotelToday(hotelId);
        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        DateTime? oldEnd = null;
        await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        try
        {
            await using (var read = new SqlCommand(@"
SELECT TOP (1) COALESCE(TRY_CONVERT(date,BlockEndDate,110),TRY_CONVERT(date,BlockEndDate,23),TRY_CONVERT(date,BlockEndDate)) E
FROM dbo.RoomBlocksTB WITH (UPDLOCK,HOLDLOCK)
WHERE HotelID=@hotel AND BlockID=@id AND ISNULL(IsActive,0)=1;", cn, tx))
            {
                read.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                read.Parameters.Add("@id", SqlDbType.Int).Value = request.BlockId;
                var oldEndValue = await read.ExecuteScalarAsync(ct);
                if (oldEndValue is DateTime oldEndDate)
                    oldEnd = oldEndDate.Date;
                else if (oldEndValue != null && oldEndValue != DBNull.Value && DateTime.TryParse(Convert.ToString(oldEndValue, CultureInfo.InvariantCulture), out var parsedOldEnd))
                    oldEnd = parsedOldEnd.Date;
            }
            if (!oldEnd.HasValue) return FrontDeskOperationResult.Fail("Room block was not found.");
            if (oldEnd.Value.Date < today) return FrontDeskOperationResult.Ok("Room is already active.");
            await using (var cmd = new SqlCommand(@"
UPDATE dbo.RoomBlocksTB SET BlockEndDate=@end,IsActive=0 WHERE HotelID=@hotel AND BlockID=@id;", cn, tx))
            {
                cmd.Parameters.Add("@end", SqlDbType.VarChar, 20).Value = today.AddDays(-1).ToString("MM-dd-yyyy", CultureInfo.InvariantCulture);
                cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                cmd.Parameters.Add("@id", SqlDbType.Int).Value = request.BlockId;
                await cmd.ExecuteNonQueryAsync(ct);
            }
            await InsertLogAsync(cn, tx, hotelId, userId, userName, ip, string.Empty, "ACTIVATE ROOM", $"Room {request.RoomNo} activated from {today:yyyy-MM-dd}.", ct);
            await tx.CommitAsync(ct);
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync(ct);
            _logger.Error(ex, "Unable to activate room for block {BlockId}.", request.BlockId);
            await _dbLogger.LogExceptionAsync(ex, "Front Desk Calendar", "Activate Room", hotelId, userId, userName, ip, ct);
            return FrontDeskOperationResult.Fail("Unable to activate room. " + ex.Message);
        }
        QueueAvailability(hotelId, hotelName, userId, userName, ip, today, oldEnd!.Value, request.CategoryId);
        return FrontDeskOperationResult.Ok("Room activated from today.");
    }

    public async Task<FrontDeskOperationResult> MoveBookingAsync(
        string hotelId, string hotelName, string userId, string userName, string ip,
        FrontDeskBookingMoveRequest request, CancellationToken ct = default)
    {
        if (request != null && request.PaymentId == 0)
        {
            if (request.RoomAssignments is { Count: > 1 })
                return await AssignMultipleMasterOnlyReservationAsync(hotelId, hotelName, userId, userName, ip, request, ct);
            return await AssignMasterOnlyReservationAsync(hotelId, hotelName, userId, userName, ip, request, ct);
        }
        if (request == null || string.IsNullOrWhiteSpace(request.RegId) || request.PaymentId <= 0)
            return FrontDeskOperationResult.Fail("Invalid reservation move request.");
        if (request.NewArrival == default) return FrontDeskOperationResult.Fail("A valid new arrival date is required.");

        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        // WebForms room moves run under normal READ COMMITTED semantics. Serializable +
        // READPAST elsewhere in the same connection triggers SQL Server error 4132.
        await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        BookingRow? current;
        try
        {
            await ReservationChangeAudit.CaptureBeforeAsync(cn, tx, hotelId, request.RegId, ct);
            current = await GetBookingRowForUpdateAsync(cn, tx, hotelId, request.RegId, request.PaymentId, ct);
            if (current == null) return FrontDeskOperationResult.Fail("Reservation room row was not found.");

            var newRoom = string.IsNullOrWhiteSpace(request.NewRoomNo) ? "UNASSIGNED" : request.NewRoomNo.Trim();
            var isCheckedOut = IsCheckedOutStatus(current.Status);

            // Checked-out rows remain historical stays, but the room assignment can still
            // be corrected by drag/drop (including Unassigned). Preserve dates, amounts and
            // checkout status. For a real destination room, also verify that the historical
            // date span does not overlap another booking/block for that room.
            if (isCheckedOut)
            {
                // Use the persisted, locked room status, never the browser's status.
                // Re-read the current property and user grants, including for legacy accounts.
                if (!await CanDragAfterCheckOutAsync(hotelId, userId, ct))
                    return FrontDeskOperationResult.Fail("Drag After Check-Out permission is required.");

                var checkedOutTargetCategoryId = current.CategoryId;
                var checkedOutTargetCategoryName = current.CategoryName;

                var completedSameDay = current.ActualCheckoutDate.HasValue &&
                                       current.ActualCheckoutDate.Value.Date == current.Arrival.Date;
                if (completedSameDay && !string.IsNullOrWhiteSpace(request.TargetCategoryId) &&
                    !string.Equals(request.TargetCategoryId, current.CategoryId, StringComparison.OrdinalIgnoreCase))
                    return FrontDeskOperationResult.Fail("Same-day checkout room changes must remain in the original category.");
                if (!newRoom.Equals("UNASSIGNED", StringComparison.OrdinalIgnoreCase))
                {
                    var roomInfo = await GetRoomInfoAsync(cn, tx, hotelId, newRoom, ct);
                    if (roomInfo == null)
                        return FrontDeskOperationResult.Fail("Destination room does not exist.");

                    checkedOutTargetCategoryName = roomInfo.Value.CategoryName;
                    checkedOutTargetCategoryId = roomInfo.Value.CategoryId;

                    // A guest who arrived and actually departed on the same day can
                    // share that calendar date with the next incoming reservation.
                    // This is a historical room correction, NEVER a swap.
                    // Keep the existing whole-stay validation for other checkouts.
                    if (completedSameDay &&
                        !current.CategoryName.Equals(checkedOutTargetCategoryName, StringComparison.OrdinalIgnoreCase))
                        return FrontDeskOperationResult.Fail("Same-day checkout room changes must stay within the original room category.");
                    var free = completedSameDay
                        ? await CanPlaceCompletedSameDayCheckoutAsync(cn, tx, hotelId, newRoom,
                            current.ActualCheckoutDate!.Value.Date, request.PaymentId, ct)
                        : await IsRoomFreeAsync(cn, tx, hotelId, newRoom,
                            current.Arrival.Date, current.Departure.Date, request.PaymentId, ct);
                    if (!free)
                        return FrontDeskOperationResult.Fail("Destination room is not available for the checked-out stay dates.");
                }

                if (string.Equals(current.RoomNo ?? string.Empty, newRoom, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(current.CategoryId ?? string.Empty, checkedOutTargetCategoryId ?? string.Empty, StringComparison.OrdinalIgnoreCase))
                {
                    await tx.CommitAsync(ct);
                    return FrontDeskOperationResult.Ok("Checked-out room assignment is unchanged.");
                }

                await using (var moveClosed = new SqlCommand(@"
UPDATE dbo.payments
SET room_no=@room,[Type]=@type,category_id=@category
WHERE hotel_id=@hotel AND reg_id=@reg AND ID=@id
  AND LTRIM(RTRIM(ISNULL(descr,'')))='Room Rent'
  AND LOWER(LTRIM(RTRIM(ISNULL(res_status,'')))) IN ('check out','checkout','checked out');", cn, tx))
                {
                    moveClosed.Parameters.Add("@room", SqlDbType.VarChar, 50).Value = newRoom;
                    moveClosed.Parameters.Add("@type", SqlDbType.VarChar, 150).Value = checkedOutTargetCategoryName;
                    moveClosed.Parameters.Add("@category", SqlDbType.VarChar, 100).Value = checkedOutTargetCategoryId;
                    moveClosed.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                    moveClosed.Parameters.Add("@reg", SqlDbType.VarChar, 100).Value = NormalizeRegId(request.RegId);
                    moveClosed.Parameters.Add("@id", SqlDbType.Int).Value = request.PaymentId;
                    if (await moveClosed.ExecuteNonQueryAsync(ct) != 1)
                        throw new InvalidOperationException("The checked-out room changed before the move was saved. Refresh and try again.");
                }

                await InsertRoomChangeLogAsync(cn, tx, hotelId, request.RegId,
                    current.CategoryId, checkedOutTargetCategoryId, current.CategoryName, checkedOutTargetCategoryName,
                    current.RoomNo, newRoom, userId, userName, ip,
                    $"Checked-out room assignment corrected by drag/drop; PaymentId={request.PaymentId}.", ct);
                await InsertLogAsync(cn, tx, hotelId, userId, userName, ip, request.RegId,
                    newRoom.Equals("UNASSIGNED", StringComparison.OrdinalIgnoreCase)
                        ? "CALENDAR MOVE TO UNASSIGNED"
                        : "CALENDAR MOVE CHECKED OUT",
                    $"Checked-out room {current.RoomNo} → {newRoom}" +
                    (current.CategoryName == checkedOutTargetCategoryName ? "." : $"; category: {checkedOutTargetCategoryName}."), ct);

                await tx.CommitAsync(ct);

                // Availability refresh is still useful for historical reports/calendars. It
                // does not alter the checked-out status or current RoomsTB occupancy state.
                QueueAvailability(hotelId, hotelName, userId, userName, ip,
                    current.Arrival.Date, current.Departure.Date, current.CategoryId);
                if (!current.CategoryId.Equals(checkedOutTargetCategoryId, StringComparison.OrdinalIgnoreCase))
                    QueueAvailability(hotelId, hotelName, userId, userName, ip,
                        current.Arrival.Date, current.Departure.Date, checkedOutTargetCategoryId);

                return FrontDeskOperationResult.Ok(
                    newRoom.Equals("UNASSIGNED", StringComparison.OrdinalIgnoreCase)
                        ? "Checked-out guest moved to Unassigned."
                        : "Checked-out room assignment updated.",
                    new
                    {
                        roomNo = newRoom.Equals("UNASSIGNED", StringComparison.OrdinalIgnoreCase) ? string.Empty : newRoom,
                        categoryId = checkedOutTargetCategoryId,
                        categoryName = checkedOutTargetCategoryName,
                        arrival = current.Arrival,
                        departure = current.Departure
                    });
            }

            if (IsClosedStatus(current.Status))
                return FrontDeskOperationResult.Fail("A cancelled stay cannot be moved.");

            var nights = Math.Max(1, (current.Departure.Date - current.Arrival.Date).Days);
            var newArrival = request.NewArrival.Date;
            var newDeparture = newArrival.AddDays(nights);
            var targetCategoryId = request.TargetCategoryId.Trim();
            var targetCategoryName = request.TargetCategoryName.Trim();

            if (!newRoom.Equals("UNASSIGNED", StringComparison.OrdinalIgnoreCase))
            {
                var roomInfo = await GetRoomInfoAsync(cn, tx, hotelId, newRoom, ct);
                if (roomInfo == null) return FrontDeskOperationResult.Fail("Destination room does not exist.");
                targetCategoryName = roomInfo.Value.CategoryName;
                targetCategoryId = roomInfo.Value.CategoryId;
                if (!await IsRoomFreeAsync(cn, tx, hotelId, newRoom, newArrival, newDeparture, request.PaymentId, ct))
                    return FrontDeskOperationResult.Fail("Destination room is no longer available for those dates.");
            }

            var categoryChanged = !current.CategoryName.Equals(targetCategoryName, StringComparison.OrdinalIgnoreCase);
            if (categoryChanged && (!request.NightlyRateOverride.HasValue || request.NightlyRateOverride.Value < 0))
            {
                var suggested = await GetCategoryRateAsync(cn, tx, hotelId, targetCategoryId, targetCategoryName, newArrival, ct);
                return FrontDeskOperationResult.Fail("A nightly rate is required because the room category changed.", new
                {
                    requiresRate = true,
                    suggestedRate = suggested,
                    oldCategory = current.CategoryName,
                    newCategory = targetCategoryName
                });
            }

            decimal newBase = current.Rate;
            decimal newGst = current.Gst;
            decimal newBed = current.Bed;
            decimal newTotal = current.Total;
            if (categoryChanged && request.NightlyRateOverride.HasValue)
            {
                var oldBase = Math.Max(0m, current.Rate);
                var gstRatio = oldBase > 0 ? current.Gst / oldBase : 0m;
                var bedRatio = oldBase > 0 ? current.Bed / oldBase : 0m;
                newBase = Math.Round(request.NightlyRateOverride.Value * nights, 2, MidpointRounding.AwayFromZero);
                newGst = Math.Round(newBase * gstRatio, 2, MidpointRounding.AwayFromZero);
                newBed = Math.Round(newBase * bedRatio, 2, MidpointRounding.AwayFromZero);
                newTotal = newBase + newGst + newBed;
            }

            await using (var cmd = new SqlCommand(@"
UPDATE dbo.payments
SET room_no=@room,[Type]=@type,category_id=@category,
    ArrivalDate=@arrival,DepartureDate=@departure,
    rate=@rate,charge=@rate,Nights=@nights,GST=@gst,Bed=@bed,totalamount=@total
WHERE hotel_id=@hotel AND reg_id=@reg AND ID=@id AND LTRIM(RTRIM(ISNULL(descr,'')))='Room Rent';", cn, tx))
            {
                cmd.Parameters.Add("@room", SqlDbType.VarChar, 50).Value = newRoom;
                cmd.Parameters.Add("@type", SqlDbType.VarChar, 150).Value = targetCategoryName;
                cmd.Parameters.Add("@category", SqlDbType.VarChar, 100).Value = targetCategoryId;
                cmd.Parameters.Add("@arrival", SqlDbType.VarChar, 20).Value = LegacyDate(newArrival);
                cmd.Parameters.Add("@departure", SqlDbType.VarChar, 20).Value = LegacyDate(newDeparture);
                cmd.Parameters.Add("@rate", SqlDbType.Decimal).Value = newBase;
                cmd.Parameters.Add("@nights", SqlDbType.Decimal).Value = nights;
                cmd.Parameters.Add("@gst", SqlDbType.Decimal).Value = newGst;
                cmd.Parameters.Add("@bed", SqlDbType.Decimal).Value = newBed;
                cmd.Parameters.Add("@total", SqlDbType.Decimal).Value = newTotal;
                cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                cmd.Parameters.Add("@reg", SqlDbType.VarChar, 100).Value = NormalizeRegId(request.RegId);
                cmd.Parameters.Add("@id", SqlDbType.Int).Value = request.PaymentId;
                if (await cmd.ExecuteNonQueryAsync(ct) != 1)
                    throw new InvalidOperationException("The reservation changed before the move was saved. Refresh and try again.");
            }

            // The master records represent the entire reservation, not just the
            // room being dragged. A multi-room booking may span different dates,
            // so recalculate its min arrival / max departure from all active
            // Room Rent segments after every move (including single-room moves).
            // Keep this in the same transaction as the payments update.
            await SyncMasterDatesFromPaymentsAsync(cn, tx, hotelId, request.RegId, ct);
            await InsertRoomChangeLogAsync(cn, tx, hotelId, request.RegId, current.CategoryId, targetCategoryId,
                current.CategoryName, targetCategoryName, current.RoomNo, newRoom, userId, userName, ip,
                $"Drag/drop PaymentId={request.PaymentId}; {current.Arrival:yyyy-MM-dd}-{current.Departure:yyyy-MM-dd} -> {newArrival:yyyy-MM-dd}-{newDeparture:yyyy-MM-dd}", ct);
            await InsertLogAsync(cn, tx, hotelId, userId, userName, ip, request.RegId, "CALENDAR MOVE",
                $"Room {current.RoomNo} → {newRoom}" +
                (current.CategoryName == targetCategoryName ? "." : $"; category: {current.CategoryName} → {targetCategoryName}."), ct);
            await tx.CommitAsync(ct);

            var min = current.Arrival < newArrival ? current.Arrival : newArrival;
            var max = current.Departure > newDeparture ? current.Departure : newDeparture;
            QueueAvailability(hotelId, hotelName, userId, userName, ip, min, max, current.CategoryId);
            if (!current.CategoryId.Equals(targetCategoryId, StringComparison.OrdinalIgnoreCase))
                QueueAvailability(hotelId, hotelName, userId, userName, ip, min, max, targetCategoryId);

            return FrontDeskOperationResult.Ok("Reservation moved successfully.", new
            {
                roomNo = newRoom.Equals("UNASSIGNED", StringComparison.OrdinalIgnoreCase) ? string.Empty : newRoom,
                categoryId = targetCategoryId,
                categoryName = targetCategoryName,
                arrival = newArrival,
                departure = newDeparture
            });
        }
        catch (Exception ex)
        {
            try { await tx.RollbackAsync(ct); } catch { }
            _logger.Error(ex, "Calendar move failed for {RegId}/{PaymentId}.", request.RegId, request.PaymentId);
            await _dbLogger.LogExceptionAsync(ex, "Front Desk Calendar", "Move Reservation", hotelId, userId, userName, ip, ct);
            return FrontDeskOperationResult.Fail("Unable to move reservation. " + ex.Message);
        }
    }

    // One room/date segment, never every payment row for a booking.
    // This route is shared by the daily calendar and Check-In's double-click cell editor.
    public async Task<FrontDeskOperationResult> UpdateRoomOccupancyAsync(
        string hotelId, string userId, string userName, string ip,
        FrontDeskRoomOccupancyRequest request, CancellationToken ct = default, bool calendarOnly = false)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.RegId) || request.PaymentId <= 0 ||
            request.Adults < 0 || request.Children < 0 || request.Infants < 0 ||
            request.Adults > 30 || request.Children > 30 || request.Infants > 30 ||
            request.Adults + request.Children + request.Infants == 0)
            return FrontDeskOperationResult.Fail("Enter valid room guest counts (at least one guest).");
        var regId = NormalizeRegId(request.RegId);
        var permitted = await GetPermissionsAsync(hotelId, userId, string.Empty, ct, legacyOnly: !calendarOnly);
        if (permitted.StaffOnly ? !permitted.Actions.GetValueOrDefault("EditGuestCounts") : (!permitted.CanViewDetails || (!permitted.CanChangeRoom && !permitted.CanDragDrop)))
            return FrontDeskOperationResult.Fail("You do not have permission to edit room occupancy.");
        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        try
        {
            await ReservationChangeAudit.CaptureBeforeAsync(cn, tx, hotelId, regId, ct);
            // Authoritative payment row ID + hotel + reservation protect against cross-hotel edits.
            // Lock and reject checked-out/cancelled segments; no fiscal or payment amounts change.
            await using (var cmd = new SqlCommand(@"
UPDATE dbo.payments
SET room_adults=@adults, room_children=@children, room_infants=@infants
WHERE ID=@id AND hotel_id=@hotel AND reg_id=@reg
  AND LTRIM(RTRIM(ISNULL(descr,'')))='Room Rent'
  AND LOWER(LTRIM(RTRIM(ISNULL(res_status,'')))) NOT IN
    ('check out','checkout','checked out','cancelled','canceled','cancel','no show','noshow','no-show');", cn, tx))
            {
                cmd.Parameters.Add("@adults", SqlDbType.Int).Value=request.Adults;
                cmd.Parameters.Add("@children", SqlDbType.Int).Value=request.Children;
                cmd.Parameters.Add("@infants", SqlDbType.Int).Value=request.Infants;
                cmd.Parameters.Add("@id", SqlDbType.Int).Value=request.PaymentId;
                cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value=hotelId;
                cmd.Parameters.Add("@reg", SqlDbType.VarChar, 100).Value=regId;
                if (await cmd.ExecuteNonQueryAsync(ct)!=1)
                {
                    await tx.RollbackAsync(ct);
                    return FrontDeskOperationResult.Fail("Room Rent row is missing or locked for editing.");
                }
            }
            // The parent reservation counts use one latest occupancy per physical room.
            // A date extension does not create extra occupants simply because it adds a row.
            await using (var sync = new SqlCommand(@"
DECLARE @adultCount int=0,@minorCount int=0;
;WITH P AS
(
 SELECT LTRIM(RTRIM(ISNULL(room_no,''))) AS roomNo,
        ISNULL(TRY_CONVERT(int,room_adults),0) AS adults,
        ISNULL(TRY_CONVERT(int,room_children),0) AS children,
        ISNULL(TRY_CONVERT(int,room_infants),0) AS infants,
        ROW_NUMBER() OVER(PARTITION BY LTRIM(RTRIM(ISNULL(room_no,'')))
           ORDER BY CASE WHEN ID=@id THEN 0 ELSE 1 END,
                    CASE WHEN ISNULL(TRY_CONVERT(int,room_adults),0)+ISNULL(TRY_CONVERT(int,room_children),0)+ISNULL(TRY_CONVERT(int,room_infants),0)>0 THEN 0 ELSE 1 END,
                    ID DESC) AS rn
 FROM dbo.payments
 WHERE hotel_id=@hotel AND reg_id=@reg AND LTRIM(RTRIM(ISNULL(descr,'')))='Room Rent'
   AND NULLIF(LTRIM(RTRIM(ISNULL(room_no,''))),'') IS NOT NULL AND UPPER(LTRIM(RTRIM(ISNULL(room_no,''))))<>'UNASSIGNED'
   AND LOWER(LTRIM(RTRIM(ISNULL(res_status,'')))) NOT IN ('cancelled','canceled','cancel','no show','noshow','no-show')
)
SELECT @adultCount=ISNULL(SUM(adults),0),@minorCount=ISNULL(SUM(children+infants),0) FROM P WHERE rn=1;
UPDATE dbo.GuestInformationLogTB SET NumberOfAdults=@adultCount,NumberOfMinors=@minorCount WHERE hotel_id=@hotel AND reg_id=@reg;
UPDATE dbo.NewReservationsTB SET number_of_adult=@adultCount,number_of_minor=@minorCount WHERE hotel_id=@hotel AND reg_id=@reg;", cn, tx))
            {
                sync.Parameters.Add("@id", SqlDbType.Int).Value=request.PaymentId;
                sync.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value=hotelId;
                sync.Parameters.Add("@reg", SqlDbType.VarChar, 100).Value=regId;
                await sync.ExecuteNonQueryAsync(ct);
            }
            await InsertLogAsync(cn, tx, hotelId, userId, userName, ip, regId,
                "UPDATE ROOM OCCUPANCY", $"Room segment #{request.PaymentId}: Adults {request.Adults}, Children {request.Children}, Infants {request.Infants}", ct);
            await tx.CommitAsync(ct);
            return FrontDeskOperationResult.Ok("Room guest counts updated.", new
            {
                paymentId=request.PaymentId, adults=request.Adults, children=request.Children, infants=request.Infants
            });
        }
        catch(Exception ex)
        {
            try { await tx.RollbackAsync(ct); } catch { }
            _logger.Error(ex,"Unable to update room guest counts for {RegId}/{PaymentId}",regId,request.PaymentId);
            return FrontDeskOperationResult.Fail("Unable to update room guest counts. " + ex.Message);
        }
    }

    // Reservation masters store noofrooms as either "2" or grouped CSV counts ("2,1").
    private static int ParseExpectedRooms(string? text)
    {
        var sum = 0;
        foreach (var value in (text ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!int.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) || n < 0)
                return 1; // Malformed legacy record: never guess a multi-room quantity.
            if (n > 50 || sum + n > 50) return 50;
            sum += n;
        }
        return Math.Max(1, sum);
    }

    // Repair a master-only reservation that needs several physical rooms.
    // This path is deliberately separate from all existing payment-ID moves and
    // the single-room repair; every room must validate before ANY row is saved.
    private async Task<FrontDeskOperationResult> AssignMultipleMasterOnlyReservationAsync(
        string hotelId, string hotelName, string userId, string userName, string ip,
        FrontDeskBookingMoveRequest request, CancellationToken ct)
    {
        var lines = request.RoomAssignments;
        if (request.PaymentId != 0 || lines == null || lines.Count < 2 || lines.Count > 20)
            return FrontDeskOperationResult.Fail("Add between 2 and 20 physical rooms to this reservation.");
        var regId = NormalizeRegId(request.RegId);
        if (regId.Length == 0) return FrontDeskOperationResult.Fail("Reservation ID is required.");
        var allowed = await GetPermissionsAsync(hotelId, userId, string.Empty, ct);
        if (!allowed.CanDragDrop) return FrontDeskOperationResult.Fail("You do not have permission to assign rooms.");
        var roomNumbers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        decimal totalRoomRent = 0m;
        foreach (var line in lines)
        {
            if (line == null || string.IsNullOrWhiteSpace(line.RoomNo) || line.RoomNo.Trim().Length > 50 ||
                string.IsNullOrWhiteSpace(line.RatePlanId) || line.RatePlanId.Trim().Length > 100 ||
                line.RoomRentTotal <= 0m || line.RoomRentTotal > 100000000m ||
                line.Adults < 0 || line.Adults > 30 || line.Children < 0 || line.Children > 30 ||
                line.Infants < 0 || line.Infants > 30)
                return FrontDeskOperationResult.Fail("Every room needs a valid room, rate plan, amount and guest counts.");
            if (!roomNumbers.Add(line.RoomNo.Trim()))
                return FrontDeskOperationResult.Fail("The same physical room cannot be added twice.");
            totalRoomRent += Math.Round(line.RoomRentTotal, 2, MidpointRounding.AwayFromZero);
            if (totalRoomRent > 100000000m)
                return FrontDeskOperationResult.Fail("The combined Room Rent amount is too large.");
        }
        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        try
        {
            // Per-reservation lock works across app instances; the second
            // check happens under the same transaction to prevent double charges.
            await using (var lockCmd = new SqlCommand(@"
DECLARE @result int;
EXEC @result=sys.sp_getapplock @Resource=@key,@LockMode='Exclusive',
 @LockOwner='Transaction',@LockTimeout=3000;
SELECT @result;",cn,tx))
            {
                lockCmd.Parameters.Add("@key",SqlDbType.NVarChar,255).Value="FDC:assign:"+hotelId+":"+regId;
                if (Convert.ToInt32(await lockCmd.ExecuteScalarAsync(ct),CultureInfo.InvariantCulture)<0)
                    return FrontDeskOperationResult.Fail("This reservation is being updated. Please retry.");
            }
            await using (var existing = new SqlCommand(@"
SELECT CASE WHEN EXISTS(SELECT 1 FROM dbo.payments WITH (UPDLOCK,HOLDLOCK)
 WHERE hotel_id=@hotel AND reg_id=@reg AND LTRIM(RTRIM(ISNULL(descr,'')))='Room Rent')
 THEN 1 ELSE 0 END;",cn,tx))
            {
                existing.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotelId;
                existing.Parameters.Add("@reg",SqlDbType.VarChar,100).Value=regId;
                if (Convert.ToInt32(await existing.ExecuteScalarAsync(ct),CultureInfo.InvariantCulture)!=0)
                    return FrontDeskOperationResult.Fail("Room Rent has already been assigned. Refresh the calendar.");
            }

            string originalCategory=string.Empty,guestName=string.Empty,status=string.Empty,expiryText=string.Empty;
            string expectedText="1";
            var arrival=DateTime.MinValue;var departure=DateTime.MinValue;
            var originalTotal=0m;
            await using (var master = new SqlCommand(@"
;WITH src AS
(
 SELECT 1 AS prio,ID,'GI' AS src,ISNULL(room_category,'') category,
  ISNULL(res_status,'') st,LTRIM(RTRIM(CONCAT(ISNULL(GuestName,''),' ',ISNULL(LastName,'')))) guest,
  COALESCE(TRY_CONVERT(date,ArrivalDate,110),TRY_CONVERT(date,ArrivalDate,23),TRY_CONVERT(date,ArrivalDate,103),TRY_CONVERT(date,ArrivalDate)) a,
  COALESCE(TRY_CONVERT(date,DepartureDate,110),TRY_CONVERT(date,DepartureDate,23),TRY_CONVERT(date,DepartureDate,103),TRY_CONVERT(date,DepartureDate)) d,
  ISNULL(TRY_CONVERT(decimal(18,2),total_amount),0) total,
  ISNULL(CONVERT(varchar(100),noofrooms),'1') countText,ISNULL(CONVERT(varchar(50),expirydate),'') expiry
 FROM dbo.GuestInformationLogTB WITH (UPDLOCK,HOLDLOCK) WHERE hotel_id=@hotel AND reg_id=@reg
 UNION ALL
 SELECT 2,ID,'NR',ISNULL(room_category,''),ISNULL(res_status,''),
  LTRIM(RTRIM(CONCAT(ISNULL(GuestName,''),' ',ISNULL(LastName,'')))),
  COALESCE(TRY_CONVERT(date,ArrivalDate,110),TRY_CONVERT(date,ArrivalDate,23),TRY_CONVERT(date,ArrivalDate,103),TRY_CONVERT(date,ArrivalDate)),
  COALESCE(TRY_CONVERT(date,dept_date,110),TRY_CONVERT(date,dept_date,23),TRY_CONVERT(date,dept_date,103),TRY_CONVERT(date,dept_date)),
  ISNULL(TRY_CONVERT(decimal(18,2),total_amount),0),
  ISNULL(CONVERT(varchar(100),noofrooms),'1'),ISNULL(CONVERT(varchar(50),expirydate),'')
 FROM dbo.NewReservationsTB WITH (UPDLOCK,HOLDLOCK) WHERE hotel_id=@hotel AND reg_id=@reg
)
SELECT TOP (1) category,st,guest,a,d,total,countText,expiry FROM src ORDER BY prio,ID DESC;",cn,tx))
            {
                master.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotelId;
                master.Parameters.Add("@reg",SqlDbType.VarChar,100).Value=regId;
                await using var rd = await master.ExecuteReaderAsync(ct);
                if (!await rd.ReadAsync(ct)) return FrontDeskOperationResult.Fail("Reservation not found.");
                originalCategory=S(rd,"category");guestName=S(rd,"guest");status=S(rd,"st");
                expectedText=S(rd,"countText");expiryText=S(rd,"expiry");
                arrival=D(rd,"a")??DateTime.MinValue;departure=D(rd,"d")??DateTime.MinValue;
                originalTotal=M(rd,"total");
            }
            if (!new[]{"reservation","check in","provisional","tentative","booked","confirmed"}
                .Contains(status.Trim().ToLowerInvariant()))
                return FrontDeskOperationResult.Fail("This reservation is no longer active.");
            if ((status.Equals("provisional",StringComparison.OrdinalIgnoreCase) ||
                 status.Equals("tentative",StringComparison.OrdinalIgnoreCase)) &&
                TryParseProvisionalDeadline(expiryText,out var expiry) &&
                expiry <= _hotelClock.GetHotelNow(hotelId))
                return FrontDeskOperationResult.Fail("This provisional reservation has expired.");
            if (arrival==DateTime.MinValue || departure<=arrival || request.NewArrival.Date!=arrival.Date)
                return FrontDeskOperationResult.Fail("Reservation dates have changed. Refresh and retry.");
            var expected=ParseExpectedRooms(expectedText);
            if (lines.Count < expected)
                return FrontDeskOperationResult.Fail($"The booking expects {expected} rooms. Add all rooms before saving.");
            if (lines.Count > expected && !request.ConfirmRoomCountIncrease)
                return FrontDeskOperationResult.Fail("Confirm the increase in booked rooms before saving.");

            // Lock rooms in a deterministic order. Availability and council access
            // are checked for EVERY destination before inserting the first charge.
            foreach (var number in roomNumbers.OrderBy(x=>x,StringComparer.OrdinalIgnoreCase))
            {
                await using var roomLock = new SqlCommand(@"
DECLARE @result int;
EXEC @result=sys.sp_getapplock @Resource=@key,@LockMode='Exclusive',
 @LockOwner='Transaction',@LockTimeout=3000;
SELECT @result;",cn,tx);
                roomLock.Parameters.Add("@key",SqlDbType.NVarChar,255).Value=
                    "FDC:room:"+hotelId+":"+number+":"+arrival.ToString("yyyyMMdd",CultureInfo.InvariantCulture)+":"+departure.ToString("yyyyMMdd",CultureInfo.InvariantCulture);
                if (Convert.ToInt32(await roomLock.ExecuteScalarAsync(ct),CultureInfo.InvariantCulture)<0)
                    return FrontDeskOperationResult.Fail("A destination room is currently being assigned. Please retry.");
            }

            var rows = new List<(string Room,string CategoryId,string Category,string Plan,string PlanName,
                decimal Amount,int Adults,int Children,int Infants)>();
            foreach (var line in lines)
            {
                var room=line.RoomNo.Trim();
                var info=await GetRoomInfoAsync(cn,tx,hotelId,room,ct);
                if (!info.HasValue || string.IsNullOrWhiteSpace(info.Value.CategoryId))
                    return FrontDeskOperationResult.Fail("The selected room/category is unavailable: "+room);
                var cat=info.Value.CategoryName;
                var catId=info.Value.CategoryId;
                var planId=line.RatePlanId.Trim();
                await using var plan = new SqlCommand(@"
SELECT TOP (1) planname FROM dbo.category_plan
WHERE hotel_id=@hotel AND CONVERT(varchar(100),localplanid)=@plan
  AND (LTRIM(RTRIM(ISNULL(category,'')))=@cat OR CONVERT(varchar(100),category_id)=@catId)
ORDER BY ID DESC;",cn,tx);
                plan.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotelId;
                plan.Parameters.Add("@plan",SqlDbType.VarChar,100).Value=planId;
                plan.Parameters.Add("@cat",SqlDbType.VarChar,150).Value=cat;
                plan.Parameters.Add("@catId",SqlDbType.VarChar,100).Value=catId;
                var name=Convert.ToString(await plan.ExecuteScalarAsync(ct),CultureInfo.InvariantCulture)??string.Empty;
                if (name.Length==0)
                    return FrontDeskOperationResult.Fail("The selected plan is not available for room "+room);
                await using (var access=new SqlCommand(@"
SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.Hms_accounts ha
 WHERE CONVERT(varchar(100),ha.user_id)=@user
 AND LOWER(LTRIM(RTRIM(ISNULL(ha.role,''))))='council')
 AND NOT EXISTS (SELECT 1 FROM dbo.UserRoomAccess a
 WHERE a.HotelId=@hotel AND a.RoomNo=@room
 AND CONVERT(varchar(100),a.UserId)=@user)
 THEN 0 ELSE 1 END;",cn,tx))
                {
                    access.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotelId;
                    access.Parameters.Add("@room",SqlDbType.VarChar,50).Value=room;
                    access.Parameters.Add("@user",SqlDbType.VarChar,100).Value=userId;
                    if (Convert.ToInt32(await access.ExecuteScalarAsync(ct),CultureInfo.InvariantCulture)==0)
                        return FrontDeskOperationResult.Fail("No permission to assign room "+room);
                }
                if (!await IsRoomFreeAsync(cn,tx,hotelId,room,arrival,departure,0,ct))
                    return FrontDeskOperationResult.Fail("Room "+room+" is already occupied or blocked for this stay.");
                rows.Add((room,catId,cat,planId,name,
                    Math.Round(line.RoomRentTotal,2,MidpointRounding.AwayFromZero),
                    line.Adults,line.Children,line.Infants));
            }

            // Keep grouped metadata aligned: category, rate plan and count list
            // use the same ordering; payment rows hold the precise room mapping.
            var groups=rows.GroupBy(x=>new{x.CategoryId,x.Category,x.Plan,x.PlanName})
                .Select(g=>new { g.Key.CategoryId,g.Key.Category,g.Key.Plan,g.Key.PlanName,Count=g.Count() }).ToList();
            var groupCategories=string.Join(",",groups.Select(g=>g.Category));
            var groupPlans=string.Join(",",groups.Select(g=>g.Plan));
            var groupPlanNames=string.Join(",",groups.Select(g=>g.PlanName));
            var groupCategoryIds=string.Join(",",groups.Select(g=>g.CategoryId));
            var roomCsv=string.Join(",",rows.Select(x=>x.Room));
            var countCsv=string.Join(",",groups.Select(g=>g.Count.ToString(CultureInfo.InvariantCulture)));
            if (groupCategories.Length>150 || groupPlanNames.Length>300 || groupPlans.Length>300 ||
                roomCsv.Length>250 || countCsv.Length>100 || groupCategoryIds.Length>300)
                return FrontDeskOperationResult.Fail("Too many category/plan combinations. Use the reservation editor.");

            decimal extrasAmount;
            await using (var extras = new SqlCommand(@"
SELECT ISNULL(SUM(ISNULL(TRY_CONVERT(decimal(18,2),totalamount),0)),0)
FROM dbo.payments WHERE hotel_id=@hotel AND reg_id=@reg
 AND LTRIM(RTRIM(ISNULL(descr,'')))<>'Room Rent';",cn,tx))
            {
                extras.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotelId;
                extras.Parameters.Add("@reg",SqlDbType.VarChar,100).Value=regId;
                extrasAmount=Convert.ToDecimal(await extras.ExecuteScalarAsync(ct),CultureInfo.InvariantCulture);
            }
            var totalAdults=rows.Sum(x=>x.Adults);
            var totalMinors=rows.Sum(x=>x.Children+x.Infants);
            await ReservationChangeAudit.CaptureBeforeAsync(cn,tx,hotelId,regId,ct);
            await using (var update=new SqlCommand(@"
UPDATE dbo.GuestInformationLogTB
 SET room_no=@rooms,room_category=@cats,noofrooms=@counts,
     rateplan_id=@plans,rateplanname=@planNames,total_amount=@grand,
     NumberOfAdults=@adults,NumberOfMinors=@minors
 WHERE hotel_id=@hotel AND reg_id=@reg;
UPDATE dbo.NewReservationsTB
 SET room_no=@rooms,room_category=@cats,noofrooms=@counts,
     rateplan_id=@plans,rateplanname=@planNames,total_amount=@grand,
     number_of_adult=@adults,number_of_minor=@minors
 WHERE hotel_id=@hotel AND reg_id=@reg;",cn,tx))
            {
                update.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotelId;
                update.Parameters.Add("@reg",SqlDbType.VarChar,100).Value=regId;
                update.Parameters.Add("@rooms",SqlDbType.VarChar,250).Value=roomCsv;
                update.Parameters.Add("@cats",SqlDbType.VarChar,150).Value=groupCategories;
                update.Parameters.Add("@counts",SqlDbType.VarChar,100).Value=countCsv;
                update.Parameters.Add("@plans",SqlDbType.VarChar,300).Value=groupPlans;
                update.Parameters.Add("@planNames",SqlDbType.VarChar,300).Value=groupPlanNames;
                update.Parameters.Add("@grand",SqlDbType.Decimal).Value=totalRoomRent+extrasAmount;
                update.Parameters.Add("@adults",SqlDbType.Int).Value=totalAdults;
                update.Parameters.Add("@minors",SqlDbType.Int).Value=totalMinors;
                await update.ExecuteNonQueryAsync(ct);
            }
            var roomStatus=status.Trim().Equals("booked",StringComparison.OrdinalIgnoreCase) ||
                status.Trim().Equals("confirmed",StringComparison.OrdinalIgnoreCase)
                    ? "reservation" : status.Trim();
            foreach (var row in rows)
            {
                await using (var insert = new SqlCommand(@"
INSERT INTO dbo.payments
(currentdate,deductioninfo,descr,[Type],NumberOfRoom,Rate,Charge,GST,Bed,Nights,
 totalamount,reg_id,payment_status,hid,cb_status,room_no,res_status,visit_id,
 hotel_id,ipAddress,systemUser,systemName,discount,suffle_type,
 category_id,rateplan,rateplanname,guestname,room_adults,room_children,room_infants,ArrivalDate,DepartureDate)
VALUES
(@now,'0','Room Rent',@category,1,@amount,@amount,0,0,@nights,
 @amount,@reg,'unpaid',@user,'1',@room,@status,'',
 @hotel,@ip,@userName,'FrontDeskCalendar',0,'Manual',
 @categoryId,@plan,@planName,@guest,@adults,@children,@infants,@arrival,@departure);",cn,tx))
                {
                    insert.Parameters.Add("@now",SqlDbType.DateTime).Value=_hotelClock.GetHotelNow(hotelId);
                    insert.Parameters.Add("@category",SqlDbType.VarChar,150).Value=row.Category;
                    insert.Parameters.Add("@amount",SqlDbType.Decimal).Value=row.Amount;
                    insert.Parameters.Add("@nights",SqlDbType.Int).Value=(departure-arrival).Days;
                    insert.Parameters.Add("@reg",SqlDbType.VarChar,100).Value=regId;
                    insert.Parameters.Add("@user",SqlDbType.VarChar,50).Value=userId;
                    insert.Parameters.Add("@room",SqlDbType.VarChar,50).Value=row.Room;
                    insert.Parameters.Add("@status",SqlDbType.VarChar,30).Value=roomStatus;
                    insert.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotelId;
                    insert.Parameters.Add("@ip",SqlDbType.VarChar,64).Value=ip??string.Empty;
                    insert.Parameters.Add("@userName",SqlDbType.VarChar,150).Value=userName??string.Empty;
                    insert.Parameters.Add("@categoryId",SqlDbType.VarChar,100).Value=row.CategoryId;
                    insert.Parameters.Add("@plan",SqlDbType.VarChar,100).Value=row.Plan;
                    insert.Parameters.Add("@planName",SqlDbType.VarChar,150).Value=row.PlanName;
                    insert.Parameters.Add("@guest",SqlDbType.VarChar,180).Value=guestName;
                    insert.Parameters.Add("@adults",SqlDbType.Int).Value=row.Adults;
                    insert.Parameters.Add("@children",SqlDbType.Int).Value=row.Children;
                    insert.Parameters.Add("@infants",SqlDbType.Int).Value=row.Infants;
                    insert.Parameters.Add("@arrival",SqlDbType.VarChar,20).Value=LegacyDate(arrival);
                    insert.Parameters.Add("@departure",SqlDbType.VarChar,20).Value=LegacyDate(departure);
                    await insert.ExecuteNonQueryAsync(ct);
                }
                await InsertRoomChangeLogAsync(cn,tx,hotelId,regId,string.Empty,row.CategoryId,
                    originalCategory,row.Category,"UNASSIGNED",row.Room,
                    userId,userName,ip,"Master-only multi-room assignment",ct);
            }
            await RefreshPaymentSummaryAsync(cn,tx,hotelId,regId,ct);
            await InsertLogAsync(cn,tx,hotelId,userId,userName,ip,regId,
                "CALENDAR ASSIGN MULTIPLE ROOMS",
                $"Assigned {rows.Count} rooms: {string.Join("; ",rows.Select(x=>$"{x.Room} {x.Category} / {x.PlanName} {x.Amount:0.00} (A{x.Adults}/C{x.Children}/I{x.Infants})"))}; " +
                $"Total room rent {totalRoomRent:0.00}, previous master total {originalTotal:0.00}; original expected rooms {expected}.",ct);
            await tx.CommitAsync(ct);
            foreach (var category in rows.Select(x=>x.CategoryId).Distinct(StringComparer.OrdinalIgnoreCase))
                QueueAvailability(hotelId,hotelName,userId,userName,ip,arrival,departure,category);
            return FrontDeskOperationResult.Ok($"Assigned {rows.Count} rooms and saved their individual rate plans, amounts and guest counts.");
        }
        catch(Exception ex)
        {
            try { await tx.RollbackAsync(ct); } catch { }
            _logger.Error(ex,"Failed multi-room assignment for reservation {RegId}",regId);
            await _dbLogger.LogExceptionAsync(ex,"Front Desk Calendar","Assign Multiple Rooms",hotelId,userId,userName,ip,ct);
            return FrontDeskOperationResult.Fail("Unable to assign rooms. " + ex.Message);
        }
    }

    // Only called for a calendar master reservation with no Room Rent payment row.
    // Never change the normal payment-based move path above.
    private async Task<FrontDeskOperationResult> AssignMasterOnlyReservationAsync(
        string hotelId, string hotelName, string userId, string userName, string ip,
        FrontDeskBookingMoveRequest request, CancellationToken ct)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.RegId) || request.PaymentId != 0)
            return FrontDeskOperationResult.Fail("Invalid unassigned reservation.");
        var regId = NormalizeRegId(request.RegId);
        if (regId.Length == 0) return FrontDeskOperationResult.Fail("Reservation ID is required.");
        // Require the same move permission that controls calendar drag/drop.
        var allowed = await GetPermissionsAsync(hotelId, userId, string.Empty, ct);
        if (!allowed.CanDragDrop) return FrontDeskOperationResult.Fail("You do not have permission to assign rooms.");
        var roomNo = (request.NewRoomNo ?? string.Empty).Trim();
        var categoryId = (request.TargetCategoryId ?? string.Empty).Trim();
        if (roomNo.Length > 50 || categoryId.Length > 100)
            return FrontDeskOperationResult.Fail("Invalid room or category.");
        // Prefer the explicitly edited full-stay amount. Keep the original nightly
        // parameter as a fallback for already-open browser tabs using the old form.
        if (roomNo.Length > 0 &&
            (!request.RoomRentTotal.HasValue && !request.NightlyRateOverride.HasValue))
            return FrontDeskOperationResult.Fail("Enter the confirmed total Room Rent before assigning a room.");

        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        try
        {
            // Serialise orphan assignment across multiple app instances. The
            // payment-row existence check is repeated AFTER acquiring this lock.
            await using (var claim = new SqlCommand(@"
DECLARE @result int;
EXEC @result = sys.sp_getapplock
  @Resource=@lockName,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=3000;
SELECT @result;", cn, tx))
            {
                claim.Parameters.Add("@lockName", SqlDbType.NVarChar, 255).Value = "FDC:assign:" + hotelId + ":" + regId;
                var result = Convert.ToInt32(await claim.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
                if (result < 0) return FrontDeskOperationResult.Fail("This reservation is being updated. Please retry.");
            }

            // IMPORTANT: never insert a second Room Rent row if another session
            // has already assigned this reservation.  Prevents double charging.
            await using (var existing = new SqlCommand(@"
SELECT CASE WHEN EXISTS(
    SELECT 1 FROM dbo.payments WITH (UPDLOCK,HOLDLOCK)
    WHERE hotel_id=@hotel AND reg_id=@reg
      AND LTRIM(RTRIM(ISNULL(descr,'')))='Room Rent') THEN 1 ELSE 0 END;", cn, tx))
            {
                existing.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                existing.Parameters.Add("@reg", SqlDbType.VarChar, 100).Value = regId;
                if (Convert.ToInt32(await existing.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) != 0)
                    return FrontDeskOperationResult.Fail("A Room Rent entry now exists. Refresh the calendar before moving.");
            }

            var oldCategory = string.Empty;
            var guestName = string.Empty;
            var status = string.Empty;
            var expiryText = string.Empty;
            var expectedRoomsText = "1";
            var arrival = DateTime.MinValue;
            var departure = DateTime.MinValue;
            var adults = 0;
            var children = 0;
            var masterTotal = 0m;
            await using (var source = new SqlCommand(@"
;WITH src AS
(
 SELECT 1 AS prio, id, 'GI' AS src, ISNULL(room_category,'') AS category,
   ISNULL(res_status,'') AS st,
   LTRIM(RTRIM(CONCAT(ISNULL(GuestName,''),' ',ISNULL(LastName,'')))) AS guest,
   COALESCE(TRY_CONVERT(date,ArrivalDate,110),TRY_CONVERT(date,ArrivalDate,23),TRY_CONVERT(date,ArrivalDate,103),TRY_CONVERT(date,ArrivalDate)) AS a,
   COALESCE(TRY_CONVERT(date,DepartureDate,110),TRY_CONVERT(date,DepartureDate,23),TRY_CONVERT(date,DepartureDate,103),TRY_CONVERT(date,DepartureDate)) AS d,
   ISNULL(TRY_CONVERT(int,NumberOfAdults),0) AS adults,
   ISNULL(TRY_CONVERT(int,NumberOfMinors),0) AS children,
   ISNULL(TRY_CONVERT(decimal(18,2),total_amount),0) AS master_total,
   ISNULL(CONVERT(varchar(50),expirydate),'') AS expiry,
   ISNULL(CONVERT(varchar(100),noofrooms),'1') AS room_count
 FROM dbo.GuestInformationLogTB WITH (UPDLOCK,HOLDLOCK) WHERE hotel_id=@hotel AND reg_id=@reg
 UNION ALL
 SELECT 2,id,'NR',ISNULL(room_category,''),ISNULL(res_status,''),
   LTRIM(RTRIM(CONCAT(ISNULL(GuestName,''),' ',ISNULL(LastName,'')))),
   COALESCE(TRY_CONVERT(date,ArrivalDate,110),TRY_CONVERT(date,ArrivalDate,23),TRY_CONVERT(date,ArrivalDate,103),TRY_CONVERT(date,ArrivalDate)),
   COALESCE(TRY_CONVERT(date,dept_date,110),TRY_CONVERT(date,dept_date,23),TRY_CONVERT(date,dept_date,103),TRY_CONVERT(date,dept_date)),
   ISNULL(TRY_CONVERT(int,number_of_adult),0),ISNULL(TRY_CONVERT(int,number_of_minor),0),
   ISNULL(TRY_CONVERT(decimal(18,2),total_amount),0),
   ISNULL(CONVERT(varchar(50),expirydate),''),
   ISNULL(CONVERT(varchar(100),noofrooms),'1')
 FROM dbo.NewReservationsTB WITH (UPDLOCK,HOLDLOCK) WHERE hotel_id=@hotel AND reg_id=@reg
)
SELECT TOP (1) src,category,st,guest,a,d,adults,children,master_total,expiry,room_count
FROM src ORDER BY prio,id DESC;", cn, tx))
            {
                source.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                source.Parameters.Add("@reg", SqlDbType.VarChar, 100).Value = regId;
                await using var reader = await source.ExecuteReaderAsync(ct);
                if (!await reader.ReadAsync(ct)) return FrontDeskOperationResult.Fail("Reservation not found.");
                oldCategory = S(reader, "category");
                guestName = S(reader, "guest");
                status = S(reader, "st");
                expiryText = S(reader, "expiry");
                expectedRoomsText = S(reader, "room_count");
                arrival = D(reader, "a") ?? DateTime.MinValue;
                departure = D(reader, "d") ?? DateTime.MinValue;
                adults = I(reader, "adults");
                children = I(reader, "children");
                masterTotal = M(reader, "master_total");
            }
            if (!new[] { "reservation", "check in", "provisional", "tentative", "booked", "confirmed" }
                  .Contains(status.Trim().ToLowerInvariant()))
                return FrontDeskOperationResult.Fail("The reservation is not active. Refresh the calendar.");
            if ((status.Equals("provisional", StringComparison.OrdinalIgnoreCase) ||
                 status.Equals("tentative", StringComparison.OrdinalIgnoreCase)) &&
                TryParseProvisionalDeadline(expiryText, out var expiredAt) &&
                expiredAt <= _hotelClock.GetHotelNow(hotelId))
                return FrontDeskOperationResult.Fail("This provisional reservation has expired.");
            if (arrival == DateTime.MinValue || departure <= arrival)
                return FrontDeskOperationResult.Fail("The reservation has invalid stay dates.");
            // A room assignment cannot silently shift the original master stay.
            if (request.NewArrival.Date != arrival.Date)
                return FrontDeskOperationResult.Fail("Room assignment must preserve the original arrival date.");

            // The room assignment form may submit edited occupancy counts.
            // Old API clients can omit these and keep the prior master-based values.
            var infants = 0;
            var hasEditedCounts = request.RoomAdults.HasValue && request.RoomChildren.HasValue && request.RoomInfants.HasValue;
            if (roomNo.Length > 0 && hasEditedCounts)
            {
                if (request.RoomAdults!.Value < 0 || request.RoomAdults.Value > 30 ||
                    request.RoomChildren!.Value < 0 || request.RoomChildren.Value > 30 ||
                    request.RoomInfants!.Value < 0 || request.RoomInfants.Value > 30 ||
                    request.RoomAdults.Value + request.RoomChildren.Value + request.RoomInfants.Value == 0)
                    return FrontDeskOperationResult.Fail("Enter valid Adults, Children and Infants for this room.");
                adults = request.RoomAdults.Value;
                children = request.RoomChildren.Value;
                infants = request.RoomInfants.Value;
            }

            // The repair action creates precisely one room row. A multi-room
            // reservation needs the existing multi-room editor, not a partial
            // silent repair which could understate inventory or revenue.
            var expectedRooms = ParseExpectedRooms(expectedRoomsText);
            if (roomNo.Length > 0 && expectedRooms > 1)
                return FrontDeskOperationResult.Fail(
                    "This reservation expects multiple rooms. Please assign them through the existing reservation editor.");

            var categoryName = oldCategory.Trim();
            var selectedPlanId = string.Empty;
            var selectedPlanName = string.Empty;
            var confirmedTotal = 0m;
            if (roomNo.Length > 0)
            {
                var info = await GetRoomInfoAsync(cn, tx, hotelId, roomNo, ct);
                if (!info.HasValue || info.Value.CategoryId.Length == 0)
                    return FrontDeskOperationResult.Fail("The destination room/category is unavailable.");
                categoryId = info.Value.CategoryId;
                categoryName = info.Value.CategoryName;
                var nightsForTotal = Math.Max(1, (departure.Date - arrival.Date).Days);
                confirmedTotal = request.RoomRentTotal ??
                    Math.Round((request.NightlyRateOverride ?? 0m) * nightsForTotal, 2, MidpointRounding.AwayFromZero);
                if (confirmedTotal <= 0m || confirmedTotal > 100000000m)
                    return FrontDeskOperationResult.Fail("Enter a valid total Room Rent amount.");
                selectedPlanId = (request.RatePlanId ?? string.Empty).Trim();
                if (selectedPlanId.Length == 0)
                    return FrontDeskOperationResult.Fail("Select a rate plan before assigning the room.");
                // Never accept a plan from another hotel/category based on the client label.
                await using (var planCmd = new SqlCommand(@"SELECT TOP(1) planname FROM dbo.category_plan
WHERE hotel_id=@hotel AND CONVERT(varchar(100),localplanid)=@plan
  AND (LTRIM(RTRIM(ISNULL(category,'')))=@category
       OR CONVERT(varchar(100),category_id)=@categoryId)
ORDER BY ID DESC;", cn, tx))
                {
                    planCmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                    planCmd.Parameters.Add("@plan", SqlDbType.VarChar, 100).Value = selectedPlanId;
                    planCmd.Parameters.Add("@category", SqlDbType.VarChar, 150).Value = categoryName;
                    planCmd.Parameters.Add("@categoryId", SqlDbType.VarChar, 100).Value = categoryId;
                    selectedPlanName = Convert.ToString(await planCmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) ?? string.Empty;
                    if (selectedPlanName.Length == 0)
                        return FrontDeskOperationResult.Fail("The selected rate plan does not belong to this room category. Refresh and select again.");
                }
                await using (var councilAccess = new SqlCommand(@"
SELECT CASE WHEN EXISTS (
    SELECT 1 FROM dbo.Hms_accounts ha
    WHERE CONVERT(varchar(100),ha.user_id)=@user
      AND LOWER(LTRIM(RTRIM(ISNULL(ha.role,''))))='council')
 AND NOT EXISTS (
    SELECT 1 FROM dbo.UserRoomAccess a
    WHERE a.HotelId=@hotel AND a.RoomNo=@room
      AND CONVERT(varchar(100),a.UserId)=@user)
THEN 0 ELSE 1 END;", cn, tx))
                {
                    councilAccess.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                    councilAccess.Parameters.Add("@room", SqlDbType.VarChar, 50).Value = roomNo;
                    councilAccess.Parameters.Add("@user", SqlDbType.VarChar, 100).Value = userId;
                    if (Convert.ToInt32(await councilAccess.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) == 0)
                        return FrontDeskOperationResult.Fail("You do not have access to the destination room.");
                }
                if (!await IsRoomFreeAsync(cn, tx, hotelId, roomNo, arrival, departure, 0, ct))
                    return FrontDeskOperationResult.Fail("The destination room is occupied or blocked for these dates.");
            }
            else
            {
                // Category-to-category Unassigned moves do not create a charge.
                await using var checkCategory = new SqlCommand(@"
SELECT TOP(1) description FROM dbo.create_room
WHERE hotel_id=@hotel AND CONVERT(varchar(100),localcategoryid)=@catid
  AND LTRIM(RTRIM(ISNULL(category,'')))='Room Rent';", cn, tx);
                checkCategory.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                checkCategory.Parameters.Add("@catid", SqlDbType.VarChar, 100).Value = categoryId;
                var value = await checkCategory.ExecuteScalarAsync(ct);
                if (value == null || value == DBNull.Value)
                    return FrontDeskOperationResult.Fail("Select a valid category for the unassigned reservation.");
                categoryName = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
            }

            await ReservationChangeAudit.CaptureBeforeAsync(cn, tx, hotelId, regId, ct);
            // The reservation is authoritative; update only the category/room
            // assignment fields, not dates, paid status, or booking status.
            await using (var masters = new SqlCommand(@"
UPDATE dbo.GuestInformationLogTB SET room_category=@category,room_no=CASE WHEN @room='' THEN room_no ELSE @room END
WHERE hotel_id=@hotel AND reg_id=@reg;
UPDATE dbo.NewReservationsTB SET room_category=@category,room_no=CASE WHEN @room='' THEN room_no ELSE @room END
WHERE hotel_id=@hotel AND reg_id=@reg;", cn, tx))
            {
                masters.Parameters.Add("@category", SqlDbType.VarChar, 150).Value = categoryName;
                masters.Parameters.Add("@room", SqlDbType.VarChar, 50).Value = roomNo;
                masters.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                masters.Parameters.Add("@reg", SqlDbType.VarChar, 100).Value = regId;
                await masters.ExecuteNonQueryAsync(ct);
            }

            if (roomNo.Length > 0)
            {
                var nights = Math.Max(1, (departure.Date - arrival.Date).Days);
                var baseAmount = Math.Round(confirmedTotal, 2, MidpointRounding.AwayFromZero);
                // If the reservation already has separate extras, do not erase them
                // from its grand total when setting the edited Room Rent charge.
                decimal extraAmount;
                await using (var extras = new SqlCommand(@"SELECT ISNULL(SUM(ISNULL(TRY_CONVERT(decimal(18,2),totalamount),0)),0)
FROM dbo.payments WHERE hotel_id=@hotel AND reg_id=@reg
  AND LTRIM(RTRIM(ISNULL(descr,'')))<>'Room Rent';", cn, tx))
                {
                    extras.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                    extras.Parameters.Add("@reg", SqlDbType.VarChar, 100).Value = regId;
                    extraAmount = Convert.ToDecimal(await extras.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
                }
                await using (var masterAmounts = new SqlCommand(@"
UPDATE dbo.GuestInformationLogTB
SET total_amount=@grand,rateplan_id=@plan,rateplanname=@planName,
    NumberOfAdults=CASE WHEN @edited=1 THEN @adults ELSE NumberOfAdults END,
    NumberOfMinors=CASE WHEN @edited=1 THEN @minors ELSE NumberOfMinors END
WHERE hotel_id=@hotel AND reg_id=@reg;
UPDATE dbo.NewReservationsTB
SET total_amount=@grand,rateplan_id=@plan,rateplanname=@planName,
    number_of_adult=CASE WHEN @edited=1 THEN @adults ELSE number_of_adult END,
    number_of_minor=CASE WHEN @edited=1 THEN @minors ELSE number_of_minor END
WHERE hotel_id=@hotel AND reg_id=@reg;", cn, tx))
                {
                    masterAmounts.Parameters.Add("@grand", SqlDbType.Decimal).Value = baseAmount + extraAmount;
                    masterAmounts.Parameters.Add("@edited", SqlDbType.Bit).Value = hasEditedCounts;
                    masterAmounts.Parameters.Add("@adults", SqlDbType.Int).Value = adults;
                    masterAmounts.Parameters.Add("@minors", SqlDbType.Int).Value = children + infants;
                    masterAmounts.Parameters.Add("@plan", SqlDbType.VarChar, 100).Value = selectedPlanId;
                    masterAmounts.Parameters.Add("@planName", SqlDbType.VarChar, 150).Value = selectedPlanName;
                    masterAmounts.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                    masterAmounts.Parameters.Add("@reg", SqlDbType.VarChar, 100).Value = regId;
                    await masterAmounts.ExecuteNonQueryAsync(ct);
                }
                // Explicit rate confirmation; never create tax, discounts or
                // nightly amounts from an unrelated default rate or master total.
                await using var insert = new SqlCommand(@"
INSERT INTO dbo.payments
(currentdate,deductioninfo,descr,[Type],NumberOfRoom,Rate,Charge,GST,Bed,Nights,
 totalamount,reg_id,payment_status,hid,cb_status,room_no,res_status,visit_id,
 hotel_id,ipAddress,systemUser,systemName,discount,suffle_type,
 category_id,rateplan,rateplanname,guestname,room_adults,room_children,room_infants,ArrivalDate,DepartureDate)
VALUES
(@now,'0','Room Rent',@category,1,@rate,@rate,0,0,@nights,
 @rate,@reg,'unpaid',@user,'1',@room,@status,'',
 @hotel,@ip,@userName,'FrontDeskCalendar',0,'Manual',
 @categoryId,@plan,@planName,@guestName,@adults,@children,@infants,@arrival,@departure);", cn, tx);
                insert.Parameters.Add("@now", SqlDbType.DateTime).Value = _hotelClock.GetHotelNow(hotelId);
                insert.Parameters.Add("@category", SqlDbType.VarChar, 150).Value = categoryName;
                insert.Parameters.Add("@rate", SqlDbType.Decimal).Value = baseAmount;
                insert.Parameters.Add("@nights", SqlDbType.Int).Value = nights;
                insert.Parameters.Add("@reg", SqlDbType.VarChar, 100).Value = regId;
                insert.Parameters.Add("@user", SqlDbType.VarChar, 50).Value = userId;
                insert.Parameters.Add("@room", SqlDbType.VarChar, 50).Value = roomNo;
                insert.Parameters.Add("@status", SqlDbType.VarChar, 30).Value =
                    status.Trim().Equals("booked", StringComparison.OrdinalIgnoreCase) ||
                    status.Trim().Equals("confirmed", StringComparison.OrdinalIgnoreCase)
                        ? "reservation" : status.Trim();
                insert.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                insert.Parameters.Add("@ip", SqlDbType.VarChar, 64).Value = ip ?? string.Empty;
                insert.Parameters.Add("@userName", SqlDbType.VarChar, 150).Value = userName ?? string.Empty;
                insert.Parameters.Add("@categoryId", SqlDbType.VarChar, 100).Value = categoryId;
                insert.Parameters.Add("@plan", SqlDbType.VarChar, 100).Value = selectedPlanId;
                insert.Parameters.Add("@planName", SqlDbType.VarChar, 150).Value = selectedPlanName;
                insert.Parameters.Add("@guestName", SqlDbType.VarChar, 180).Value = guestName;
                insert.Parameters.Add("@adults", SqlDbType.Int).Value = adults;
                insert.Parameters.Add("@children", SqlDbType.Int).Value = children;
                insert.Parameters.Add("@infants", SqlDbType.Int).Value = infants;
                insert.Parameters.Add("@arrival", SqlDbType.VarChar, 20).Value = LegacyDate(arrival);
                insert.Parameters.Add("@departure", SqlDbType.VarChar, 20).Value = LegacyDate(departure);
                await insert.ExecuteNonQueryAsync(ct);
                await RefreshPaymentSummaryAsync(cn, tx, hotelId, regId, ct);
            }

            await InsertRoomChangeLogAsync(cn, tx, hotelId, regId, string.Empty,
                categoryId, oldCategory.Length == 0 ? "Unknown" : oldCategory,
                categoryName, "UNASSIGNED", roomNo.Length == 0 ? "UNASSIGNED" : roomNo,
                userId, userName, ip, "Master-only reservation room assignment", ct);
            await InsertLogAsync(cn, tx, hotelId, userId, userName, ip, regId,
                "CALENDAR ASSIGN MISSING ROOM RENT",
                "Unassigned " + oldCategory + " -> " + categoryName + "/" +
                (roomNo.Length == 0 ? "UNASSIGNED" : roomNo) +
                (roomNo.Length == 0 ? "" : $"; Plan: {selectedPlanName} ({selectedPlanId}); Room Rent: {confirmedTotal:0.00}; Original master total: {masterTotal:0.00}; Adults: {adults}; Children: {children}; Infants: {infants}"), ct);
            await tx.CommitAsync(ct);
            QueueAvailability(hotelId, hotelName, userId, userName, ip, arrival, departure, categoryId);
            return FrontDeskOperationResult.Ok(roomNo.Length == 0
                ? "Unassigned reservation moved to the selected category."
                : "Missing room-rent entry created and room assigned. Verify the reservation balance.");
        }
        catch (Exception ex)
        {
            try { await tx.RollbackAsync(ct); } catch { }
            _logger.Error(ex, "Master-only reservation assignment failed for {RegId}.", regId);
            await _dbLogger.LogExceptionAsync(ex, "Front Desk Calendar", "Assign Missing Room Rent", hotelId, userId, userName, ip, ct);
            return FrontDeskOperationResult.Fail("Unable to assign the reservation. " + ex.Message);
        }
    }

    public async Task<FrontDeskOperationResult> ResizeBookingAsync(
        string hotelId, string hotelName, string userId, string userName, string ip,
        FrontDeskBookingResizeRequest request, CancellationToken ct = default)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.RegId) || request.PaymentId <= 0)
            return FrontDeskOperationResult.Fail("Invalid reservation resize request.");
        if (request.NewArrival == default || request.NewDeparture == default)
            return FrontDeskOperationResult.Fail("Valid reservation dates are required.");

        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);

        try
        {
            await ReservationChangeAudit.CaptureBeforeAsync(cn, tx, hotelId, request.RegId, ct);
            var current = await GetBookingRowForUpdateAsync(cn, tx, hotelId, request.RegId, request.PaymentId, ct);
            if (current == null) return FrontDeskOperationResult.Fail("Reservation room row was not found.");
            if (IsClosedStatus(current.Status)) return FrontDeskOperationResult.Fail("A checked-out/cancelled stay cannot be changed.");

            var newArrival = request.NewArrival.Date;
            var newDeparture = request.NewDeparture.Date;

            if (newArrival != current.Arrival.Date)
                return FrontDeskOperationResult.Fail("Calendar resize can change the departure date only.");
            if (newDeparture <= newArrival)
                return FrontDeskOperationResult.Fail("A stay must be at least one night.");

            var isExtend = newDeparture > current.Departure.Date;
            var isShrink = newDeparture < current.Departure.Date;
            if (!isExtend && !isShrink)
                return FrontDeskOperationResult.Ok("Reservation dates are unchanged.");

            if (!current.RoomNo.Equals("UNASSIGNED", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(current.RoomNo) &&
                !await IsRoomFreeAsync(cn, tx, hotelId, current.RoomNo, newArrival, newDeparture, request.PaymentId, ct))
            {
                return FrontDeskOperationResult.Fail("Room is not available for the selected dates.");
            }

            var oldNights = Math.Max(1, (current.Departure.Date - current.Arrival.Date).Days);
            var currentPerNight = oldNights > 0
                ? Math.Round(current.Rate / oldNights, 2, MidpointRounding.AwayFromZero)
                : 0m;
            var chosenPerNight = request.NightlyRateOverride.HasValue
                ? Math.Max(0m, request.NightlyRateOverride.Value)
                : currentPerNight;

            decimal resultTotal;

            if (isExtend)
            {
                var splitExtension = request.SplitReservationOnExtend;
                // When the user selects split extension in the confirmation popup:
                // - do NOT modify the original Room Rent payment row;
                // - create one new Room Rent row for the newly-added nights;
                // - apply the editable rate only to those added nights;
                // - tax on the added nights is optional and comes from the existing per-night tax history.
                string roomType = current.CategoryName;
                string roomNo = current.RoomNo;
                string planId = string.Empty;
                string planName = string.Empty;
                DateTime rowArrival = current.Arrival.Date;
                DateTime rowOldDeparture = current.Departure.Date;
                decimal oldBase = current.Rate;
                decimal oldGst = current.Gst;
                decimal oldBed = current.Bed;

                await using (var parent = new SqlCommand(@"
SELECT TOP (1)
    ID,[Type],room_no,ArrivalDate,DepartureDate,
    ISNULL(TRY_CONVERT(decimal(18,2),rate),0) rate,
    ISNULL(TRY_CONVERT(decimal(18,2),GST),0) GST,
    ISNULL(TRY_CONVERT(decimal(18,2),Bed),0) Bed,
    ISNULL(rateplan,'') rateplan,
    ISNULL(rateplanname,'') rateplanname
FROM dbo.payments WITH (UPDLOCK,ROWLOCK)
WHERE hotel_id=@hotel
  AND reg_id=@reg
  AND ID=@id
  AND LTRIM(RTRIM(ISNULL(descr,'')))='Room Rent';", cn, tx))
                {
                    parent.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                    parent.Parameters.Add("@reg", SqlDbType.VarChar, 100).Value = NormalizeRegId(request.RegId);
                    parent.Parameters.Add("@id", SqlDbType.Int).Value = request.PaymentId;

                    await using var rd = await parent.ExecuteReaderAsync(ct);
                    if (!await rd.ReadAsync(ct))
                        return FrontDeskOperationResult.Fail("Selected Room Rent payment row was not found.");

                    roomType = S(rd, "Type");
                    roomNo = S(rd, "room_no");
                    planId = S(rd, "rateplan");
                    planName = S(rd, "rateplanname");
                    oldBase = M(rd, "rate");
                    oldGst = M(rd, "GST");
                    oldBed = M(rd, "Bed");

                    var parsedArrival = ParseLegacyDateValue(rd["ArrivalDate"]);
                    var parsedDeparture = ParseLegacyDateValue(rd["DepartureDate"]);
                    if (parsedArrival.HasValue) rowArrival = parsedArrival.Value.Date;
                    if (parsedDeparture.HasValue) rowOldDeparture = parsedDeparture.Value.Date;
                }

                // Check the actual added date span against every OTHER payment row,
                // including rows belonging to the same reservation and room number.
                if (!string.IsNullOrWhiteSpace(roomNo) &&
                    !roomNo.Equals("UNASSIGNED", StringComparison.OrdinalIgnoreCase) &&
                    !await IsRoomFreeAsync(cn, tx, hotelId, roomNo, rowOldDeparture, newDeparture, request.PaymentId, ct))
                    return FrontDeskOperationResult.Fail("The extension overlaps another stay segment for this room. Choose different dates or a different room.");

                var oldRowNights = Math.Max(1, (rowOldDeparture - rowArrival).Days);
                var addedNights = (newDeparture - rowOldDeparture).Days;
                if (addedNights <= 0)
                    return FrontDeskOperationResult.Fail("New departure must be after this room's current departure date.");

                // An existing date segment under the SAME registration must also
                // block an overlap, even when that historical segment is checked out.
                // The normal room-availability check only considers active stays.
                await using (var existingSegment = new SqlCommand(@"
SELECT TOP (1) 1
FROM dbo.payments WITH (UPDLOCK,HOLDLOCK)
WHERE hotel_id=@hotel AND reg_id=@reg AND ID<>@paymentId
  AND LTRIM(RTRIM(ISNULL(room_no,'')))=@room
  AND LTRIM(RTRIM(ISNULL(descr,'')))='Room Rent'
  AND LOWER(LTRIM(RTRIM(ISNULL(res_status,'')))) NOT IN ('cancelled','canceled')
  AND COALESCE(TRY_CONVERT(date,ArrivalDate,110),TRY_CONVERT(date,ArrivalDate,23),TRY_CONVERT(date,ArrivalDate,103),TRY_CONVERT(date,ArrivalDate)) < @newDeparture
  AND @oldDeparture < COALESCE(TRY_CONVERT(date,DepartureDate,110),TRY_CONVERT(date,DepartureDate,23),TRY_CONVERT(date,DepartureDate,103),TRY_CONVERT(date,DepartureDate));", cn, tx))
                {
                    existingSegment.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                    existingSegment.Parameters.Add("@reg", SqlDbType.VarChar, 100).Value = NormalizeRegId(request.RegId);
                    existingSegment.Parameters.Add("@paymentId", SqlDbType.Int).Value = request.PaymentId;
                    existingSegment.Parameters.Add("@room", SqlDbType.VarChar, 50).Value = roomNo;
                    existingSegment.Parameters.Add("@oldDeparture", SqlDbType.Date).Value = rowOldDeparture;
                    existingSegment.Parameters.Add("@newDeparture", SqlDbType.Date).Value = newDeparture;
                    if (await existingSegment.ExecuteScalarAsync(ct) != null)
                        return FrontDeskOperationResult.Fail("This room already has a reservation entry for part of the extension dates. The extension was not saved.");
                }

                if (!request.NightlyRateOverride.HasValue)
                    chosenPerNight = oldRowNights > 0
                        ? Math.Round(oldBase / oldRowNights, 2, MidpointRounding.AwayFromZero)
                        : 0m;

                decimal gstPerNight = oldGst > 0m && oldRowNights > 0
                    ? Math.Round(oldGst / oldRowNights, 4, MidpointRounding.AwayFromZero)
                    : await GetHistoricalTaxPerNightAsync(cn, tx, hotelId, request.RegId, roomNo, roomType, planId, "GST", ct);

                decimal bedPerNight = oldBed > 0m && oldRowNights > 0
                    ? Math.Round(oldBed / oldRowNights, 4, MidpointRounding.AwayFromZero)
                    : await GetHistoricalTaxPerNightAsync(cn, tx, hotelId, request.RegId, roomNo, roomType, planId, "Bed", ct);

                var extensionBase = Math.Round(chosenPerNight * addedNights, 2, MidpointRounding.AwayFromZero);
                var extensionGst = request.IncludeTaxOnExtension
                    ? Math.Round(gstPerNight * addedNights, 2, MidpointRounding.AwayFromZero)
                    : 0m;
                var extensionBed = request.IncludeTaxOnExtension
                    ? Math.Round(bedPerNight * addedNights, 2, MidpointRounding.AwayFromZero)
                    : 0m;
                var extensionTotal = Math.Round(extensionBase + extensionGst + extensionBed, 2, MidpointRounding.AwayFromZero);

                await using (var dup = new SqlCommand(@"
SELECT COUNT(1)
FROM dbo.payments
WHERE hotel_id=@hotel
  AND reg_id=@reg
  AND LTRIM(RTRIM(ISNULL(descr,'')))='Room Rent'
  AND LTRIM(RTRIM(ISNULL(room_no,'')))=@room
  AND LTRIM(RTRIM(ISNULL([Type],'')))=@type
  AND LTRIM(RTRIM(ISNULL(rateplan,'')))=@plan
  AND COALESCE(
        TRY_CONVERT(date,ArrivalDate,110),
        TRY_CONVERT(date,ArrivalDate,23),
        TRY_CONVERT(date,ArrivalDate,101),
        TRY_CONVERT(date,ArrivalDate,103),
        TRY_CONVERT(date,ArrivalDate)
      )=@arr
  AND COALESCE(
        TRY_CONVERT(date,DepartureDate,110),
        TRY_CONVERT(date,DepartureDate,23),
        TRY_CONVERT(date,DepartureDate,101),
        TRY_CONVERT(date,DepartureDate,103),
        TRY_CONVERT(date,DepartureDate)
      )=@dep;", cn, tx))
                {
                    dup.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                    dup.Parameters.Add("@reg", SqlDbType.VarChar, 100).Value = NormalizeRegId(request.RegId);
                    dup.Parameters.Add("@room", SqlDbType.VarChar, 50).Value = roomNo;
                    dup.Parameters.Add("@type", SqlDbType.VarChar, 150).Value = roomType;
                    dup.Parameters.Add("@plan", SqlDbType.VarChar, 100).Value = planId;
                    dup.Parameters.Add("@arr", SqlDbType.Date).Value = rowOldDeparture;
                    dup.Parameters.Add("@dep", SqlDbType.Date).Value = newDeparture;
                    if (Convert.ToInt32(await dup.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) > 0)
                        return FrontDeskOperationResult.Fail("Extension row already exists for the selected dates. Please refresh the calendar.");
                }

                var extensionOccupancy = await ReadExtensionOccupancyAsync(
                    cn, tx, hotelId, NormalizeRegId(request.RegId), roomNo, request.PaymentId, ct);
                // The production schemas used by ORA PMS are not identical.  Keep the
                // extension insert to columns that are already required by the calendar,
                // instead of depending on optional legacy columns such as visit_id.
                if (splitExtension)
                {
                    await using (var ins = new SqlCommand(@"
INSERT INTO dbo.payments
(
    [Type],room_no,ArrivalDate,DepartureDate,NumberOfRoom,
    rate,charge,Nights,totalamount,reg_id,hotel_id,
    payment_status,currentdate,descr,res_status,
    rateplan,rateplanname,GST,Bed,category_id,room_adults,room_children,room_infants,guestname,discount
)
SELECT
    [Type],room_no,@arrDate,@depDate,ISNULL(NumberOfRoom,1),
    @rate,@charge,@nights,@total,reg_id,hotel_id,
    payment_status,@currentdate,descr,res_status,
    rateplan,rateplanname,@gst,@bed,category_id,@adults,@children,@infants,guestname,0
FROM dbo.payments
WHERE ID=@parentId
  AND hotel_id=@hotel
  AND reg_id=@reg;", cn, tx))
                    {
                        ins.Parameters.Add("@arrDate", SqlDbType.VarChar, 20).Value = LegacyDate(rowOldDeparture);
                        ins.Parameters.Add("@depDate", SqlDbType.VarChar, 20).Value = LegacyDate(newDeparture);
                        ins.Parameters.Add("@rate", SqlDbType.Decimal).Value = extensionBase;
                        ins.Parameters.Add("@charge", SqlDbType.Decimal).Value = extensionBase;
                        ins.Parameters.Add("@nights", SqlDbType.Decimal).Value = addedNights;
                        ins.Parameters.Add("@total", SqlDbType.Decimal).Value = extensionTotal;
                        ins.Parameters.Add("@gst", SqlDbType.Decimal).Value = extensionGst;
                        ins.Parameters.Add("@bed", SqlDbType.Decimal).Value = extensionBed;
                        ins.Parameters.Add("@adults", SqlDbType.Int).Value = extensionOccupancy.Adults;
                        ins.Parameters.Add("@children", SqlDbType.Int).Value = extensionOccupancy.Children;
                        ins.Parameters.Add("@infants", SqlDbType.Int).Value = extensionOccupancy.Infants;
                        ins.Parameters.Add("@currentdate", SqlDbType.DateTime).Value = _hotelClock.GetHotelNow(hotelId);
                        ins.Parameters.Add("@parentId", SqlDbType.Int).Value = request.PaymentId;
                        ins.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                        ins.Parameters.Add("@reg", SqlDbType.VarChar, 100).Value = NormalizeRegId(request.RegId);

                        if (await ins.ExecuteNonQueryAsync(ct) <= 0)
                            throw new InvalidOperationException("Failed to insert the extension Room Rent row.");
                    }

                }
                else
                {
                    // Keep the same payment ID and calendar bar. Add only extension amounts;
                    // the original discount, guest details and payment status stay unchanged.
                    await using var merge = new SqlCommand(@"
UPDATE dbo.payments
SET DepartureDate=@departure, Nights=@nights, rate=@rate, charge=@rate,
    GST=@gst, Bed=@bed, totalamount=@total
WHERE hotel_id=@hotel AND reg_id=@reg AND ID=@id
  AND LTRIM(RTRIM(ISNULL(descr,'')))='Room Rent';", cn, tx);
                    var mergedBase = Math.Round(oldBase + extensionBase, 2, MidpointRounding.AwayFromZero);
                    var mergedGst = Math.Round(oldGst + extensionGst, 2, MidpointRounding.AwayFromZero);
                    var mergedBed = Math.Round(oldBed + extensionBed, 2, MidpointRounding.AwayFromZero);
                    var mergedTotal = Math.Round(Math.Max(0m, mergedBase - current.Discount) + mergedGst + mergedBed, 2, MidpointRounding.AwayFromZero);
                    merge.Parameters.Add("@departure", SqlDbType.VarChar, 20).Value = LegacyDate(newDeparture);
                    merge.Parameters.Add("@nights", SqlDbType.Decimal).Value = oldRowNights + addedNights;
                    merge.Parameters.Add("@rate", SqlDbType.Decimal).Value = mergedBase;
                    merge.Parameters.Add("@gst", SqlDbType.Decimal).Value = mergedGst;
                    merge.Parameters.Add("@bed", SqlDbType.Decimal).Value = mergedBed;
                    merge.Parameters.Add("@total", SqlDbType.Decimal).Value = mergedTotal;
                    merge.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                    merge.Parameters.Add("@reg", SqlDbType.VarChar, 100).Value = NormalizeRegId(request.RegId);
                    merge.Parameters.Add("@id", SqlDbType.Int).Value = request.PaymentId;
                    if (await merge.ExecuteNonQueryAsync(ct) != 1)
                        throw new InvalidOperationException("Reservation row changed before extension. Please refresh and try again.");
                }

                // Match WebForms: add nightly rate history only for the newly-added dates.
                if (!string.IsNullOrWhiteSpace(planId) &&
                    !string.IsNullOrWhiteSpace(current.CategoryId) &&
                    chosenPerNight > 0m)
                {
                    for (var d = rowOldDeparture; d < newDeparture; d = d.AddDays(1))
                    {
                        await using var rateCmd = new SqlCommand(@"
IF NOT EXISTS
(
    SELECT 1
    FROM dbo.NewReservationRate
    WHERE reg_id=@reg AND hotel_id=@hotel
      AND plan_name=@plan AND category_id=@category AND rate_date=@rateDate
)
BEGIN
    INSERT INTO dbo.NewReservationRate(reg_id,hotel_id,plan_name,category_id,rate_date,rate)
    VALUES(@reg,@hotel,@plan,@category,@rateDate,@rate);
END
ELSE
BEGIN
    UPDATE dbo.NewReservationRate
       SET rate=@rate
     WHERE reg_id=@reg AND hotel_id=@hotel
       AND plan_name=@plan AND category_id=@category AND rate_date=@rateDate;
END;", cn, tx);
                        rateCmd.Parameters.Add("@reg", SqlDbType.VarChar, 100).Value = NormalizeRegId(request.RegId);
                        rateCmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                        rateCmd.Parameters.Add("@plan", SqlDbType.VarChar, 100).Value = planId;
                        rateCmd.Parameters.Add("@category", SqlDbType.VarChar, 100).Value = current.CategoryId;
                        rateCmd.Parameters.Add("@rateDate", SqlDbType.Date).Value = d.Date;
                        rateCmd.Parameters.Add("@rate", SqlDbType.Decimal).Value = chosenPerNight;
                        await rateCmd.ExecuteNonQueryAsync(ct);
                    }
                }

                await SyncMasterDatesFromPaymentsAsync(cn, tx, hotelId, request.RegId, ct);
                await RefreshPaymentSummaryAsync(cn, tx, hotelId, request.RegId, ct);
                await InsertLogAsync(cn, tx, hotelId, userId, userName, ip, request.RegId,
                    "EXTEND RESERVATION",
                    $"Departure: {rowOldDeparture:dd MMM yyyy} → {newDeparture:dd MMM yyyy}; " +
                    $"Added {addedNights} night(s); nightly rate: {chosenPerNight:0.00}; " +
                    $"Extension mode: {(splitExtension ? "split" : "same room row")}; " +
                    $"Room {roomNo} guests (Adults {extensionOccupancy.Adults}, Children {extensionOccupancy.Children}, Infants {extensionOccupancy.Infants}).", ct);

                resultTotal = extensionTotal;
            }
            else
            {
                // WebForms shrink flow updates the selected Room Rent row to the reduced stay.
                var newNights = Math.Max(1, (newDeparture - newArrival).Days);
                var gstPerNight = oldNights > 0 ? current.Gst / oldNights : 0m;
                var bedPerNight = oldNights > 0 ? current.Bed / oldNights : 0m;

                var newBase = Math.Round(chosenPerNight * newNights, 2, MidpointRounding.AwayFromZero);
                var newGst = Math.Round(gstPerNight * newNights, 2, MidpointRounding.AwayFromZero);
                var newBed = Math.Round(bedPerNight * newNights, 2, MidpointRounding.AwayFromZero);
                // Discount is a fixed amount for this payment row, not the booking-wide discount.
                var newDiscount = Math.Min(Math.Max(0m, current.Discount), newBase);
                var newTotal = Math.Round(newBase - newDiscount + newGst + newBed, 2, MidpointRounding.AwayFromZero);

                await using (var cmd = new SqlCommand(@"
UPDATE dbo.payments
SET ArrivalDate=@arrival,
    DepartureDate=@departure,
    Nights=@nights,
    rate=@rate,
    charge=@rate,
    discount=@discount,
    GST=@gst,
    Bed=@bed,
    totalamount=@total
WHERE hotel_id=@hotel
  AND reg_id=@reg
  AND ID=@id
  AND LTRIM(RTRIM(ISNULL(descr,'')))='Room Rent';", cn, tx))
                {
                    cmd.Parameters.Add("@arrival", SqlDbType.VarChar, 20).Value = LegacyDate(newArrival);
                    cmd.Parameters.Add("@departure", SqlDbType.VarChar, 20).Value = LegacyDate(newDeparture);
                    cmd.Parameters.Add("@nights", SqlDbType.Decimal).Value = newNights;
                    cmd.Parameters.Add("@rate", SqlDbType.Decimal).Value = newBase;
                    cmd.Parameters.Add("@discount", SqlDbType.Decimal).Value = newDiscount;
                    cmd.Parameters.Add("@gst", SqlDbType.Decimal).Value = newGst;
                    cmd.Parameters.Add("@bed", SqlDbType.Decimal).Value = newBed;
                    cmd.Parameters.Add("@total", SqlDbType.Decimal).Value = newTotal;
                    cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                    cmd.Parameters.Add("@reg", SqlDbType.VarChar, 100).Value = NormalizeRegId(request.RegId);
                    cmd.Parameters.Add("@id", SqlDbType.Int).Value = request.PaymentId;
                    if (await cmd.ExecuteNonQueryAsync(ct) != 1)
                        throw new InvalidOperationException("Reservation row changed before save. Please refresh and try again.");
                }

                await SyncMasterDatesFromPaymentsAsync(cn, tx, hotelId, request.RegId, ct);
                await RefreshPaymentSummaryAsync(cn, tx, hotelId, request.RegId, ct);
                await InsertLogAsync(cn, tx, hotelId, userId, userName, ip, request.RegId,
                    "SHRINK RESERVATION",
                    $"Departure: {current.Departure:dd MMM yyyy} → {newDeparture:dd MMM yyyy}; " +
                    $"nightly rate: {chosenPerNight:0.00}; discount: {current.Discount:0.00} → {newDiscount:0.00}", ct);

                resultTotal = newTotal;
            }

            await tx.CommitAsync(ct);

            var availabilityStart = isExtend ? current.Departure.Date : newDeparture;
            var availabilityEnd = isExtend ? newDeparture : current.Departure.Date;
            QueueAvailability(hotelId, hotelName, userId, userName, ip, availabilityStart, availabilityEnd, current.CategoryId);

            return FrontDeskOperationResult.Ok(
                isExtend ? "Reservation extended successfully." : "Reservation shortened successfully.",
                new
                {
                    arrival = newArrival,
                    departure = newDeparture,
                    nights = Math.Max(1, (newDeparture - newArrival).Days),
                    direction = isExtend ? "extend" : "shrink",
                    nightlyRate = chosenPerNight,
                    total = resultTotal,
                    taxApplied = isExtend && request.IncludeTaxOnExtension
                });
        }
        catch (Exception ex)
        {
            try { await tx.RollbackAsync(ct); } catch { }
            _logger.Error(ex, "Calendar extend/shrink failed for {RegId}/{PaymentId}.", request.RegId, request.PaymentId);
            await _dbLogger.LogExceptionAsync(ex, "Front Desk Calendar", "Extend / Shrink Reservation", hotelId, userId, userName, ip, ct);
            return FrontDeskOperationResult.Fail("Unable to change reservation dates. " + ex.Message);
        }
    }

    /// <summary>
    /// Confirm the entire provisional booking without checking in the guest.
    /// Update the master records and all provisional charge rows atomically:
    /// the calendar renders its booking bars from payments.res_status.
    /// </summary>
    public async Task<FrontDeskOperationResult> ConfirmReservationAsync(
        string hotelId, string userId, string userName, string ip,
        FrontDeskConfirmReservationRequest request, CancellationToken ct = default)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.RegId))
            return FrontDeskOperationResult.Fail("Reservation ID is required.");

        var regId = NormalizeRegId(request.RegId);
        if (string.IsNullOrWhiteSpace(regId))
            return FrontDeskOperationResult.Fail("Reservation ID is required.");

        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        try
        {
            // A stale browser click must never confirm an unrelated booking or
            // change a reservation which has already been checked in/cancelled.
            const string verifySql = @"
SELECT CASE WHEN
    EXISTS (SELECT 1 FROM dbo.GuestInformationLogTB WITH (UPDLOCK, HOLDLOCK)
            WHERE hotel_id=@hotel AND reg_id=@reg)
    OR EXISTS (SELECT 1 FROM dbo.NewReservationsTB WITH (UPDLOCK, HOLDLOCK)
               WHERE hotel_id=@hotel AND reg_id=@reg)
    THEN 1 ELSE 0 END;
SELECT COUNT_BIG(1) FROM dbo.payments WITH (UPDLOCK, HOLDLOCK)
WHERE hotel_id=@hotel AND reg_id=@reg AND LTRIM(RTRIM(ISNULL(descr,'')))='Room Rent'
  AND LOWER(LTRIM(RTRIM(ISNULL(res_status,'')))) IN ('provisional','tentative')
  AND (@paymentId<=0 OR ID=@paymentId);";
            bool masterExists;
            long provisionalRoomRows;
            await using (var verify = new SqlCommand(verifySql, cn, tx))
            {
                verify.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                verify.Parameters.Add("@reg", SqlDbType.VarChar, 100).Value = regId;
                verify.Parameters.Add("@paymentId", SqlDbType.Int).Value = request.PaymentId;
                await using var reader = await verify.ExecuteReaderAsync(ct);
                masterExists = await reader.ReadAsync(ct) && Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture) == 1;
                await reader.NextResultAsync(ct);
                provisionalRoomRows = await reader.ReadAsync(ct) ? Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture) : 0;
            }
            if (!masterExists || provisionalRoomRows == 0)
            {
                await tx.RollbackAsync(ct);
                return FrontDeskOperationResult.Fail(
                    "This booking is no longer provisional or could not be found. Please refresh the calendar.");
            }

            // Do not let a stale calendar action confirm a booking after its
            // hotel-local provisional deadline. The expiry worker will cancel it.
            const string deadlineSql = @"
SELECT TOP (1) COALESCE(CONVERT(varchar(19),d.deadline_at,120),
  NULLIF(CONVERT(varchar(50),g.expirydate),''),NULLIF(CONVERT(varchar(50),n.expirydate),''),'') AS expiry
FROM dbo.payments p
OUTER APPLY (SELECT TOP 1 expirydate FROM dbo.GuestInformationLogTB
             WHERE hotel_id=@hotel AND reg_id=@reg ORDER BY id DESC) g
OUTER APPLY (SELECT TOP 1 expirydate FROM dbo.NewReservationsTB
             WHERE hotel_id=@hotel AND reg_id=@reg ORDER BY id DESC) n
LEFT JOIN dbo.ProvisionalReservationDeadlines d ON d.hotel_id=p.hotel_id AND d.reg_id=p.reg_id
WHERE p.hotel_id=@hotel AND p.reg_id=@reg
  AND LOWER(LTRIM(RTRIM(ISNULL(p.res_status,'')))) IN ('provisional','tentative');";
            await using (var deadlineCmd = new SqlCommand(deadlineSql, cn, tx))
            {
                deadlineCmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                deadlineCmd.Parameters.Add("@reg", SqlDbType.VarChar, 100).Value = regId;
                var deadlineRaw = Convert.ToString(await deadlineCmd.ExecuteScalarAsync(ct)) ?? string.Empty;
                if (TryParseProvisionalDeadline(deadlineRaw, out var payBy) &&
                    payBy <= _hotelClock.GetHotelNow(hotelId))
                {
                    await tx.RollbackAsync(ct);
                    return FrontDeskOperationResult.Fail("This provisional payment deadline has expired. Refresh the calendar.");
                }
            }

            await ReservationChangeAudit.CaptureBeforeAsync(cn, tx, hotelId, regId, ct);

            // This is a status-only transition. Do not create a check-in,
            // change room assignments, affect balances, or release inventory.
            const string confirmSql = @"
UPDATE dbo.payments
SET res_status='reservation'
WHERE hotel_id=@hotel AND reg_id=@reg
  AND LOWER(LTRIM(RTRIM(ISNULL(res_status,'')))) IN ('provisional','tentative');
SELECT @@ROWCOUNT;

UPDATE dbo.NewReservationsTB
SET res_status='reservation'
WHERE hotel_id=@hotel AND reg_id=@reg
  AND LOWER(LTRIM(RTRIM(ISNULL(res_status,'')))) IN ('provisional','tentative');

UPDATE dbo.GuestInformationLogTB
SET res_status='reservation'
WHERE hotel_id=@hotel AND reg_id=@reg
  AND LOWER(LTRIM(RTRIM(ISNULL(res_status,'')))) IN ('provisional','tentative');

UPDATE dbo.PaymentsUpdateTB
SET status='reservation'
WHERE hotel_id=@hotel AND reg_id=@reg
  AND LOWER(LTRIM(RTRIM(ISNULL(status,'')))) IN ('provisional','tentative');";
            int changedRows;
            await using (var confirm = new SqlCommand(confirmSql, cn, tx))
            {
                confirm.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                confirm.Parameters.Add("@reg", SqlDbType.VarChar, 100).Value = regId;
                await using var reader = await confirm.ExecuteReaderAsync(ct);
                changedRows = await reader.ReadAsync(ct)
                    ? Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture) : 0;
                // Dispose the reader before writing the reservation audit log.
                while (await reader.NextResultAsync(ct)) { }
            }
            if (changedRows <= 0)
            {
                await tx.RollbackAsync(ct);
                return FrontDeskOperationResult.Fail("Reservation status has already changed. Refresh the calendar.");
            }

            await InsertLogAsync(cn, tx, hotelId, userId, userName, ip, regId,
                "CONFIRM RESERVATION", "Provisional reservation confirmed; status changed to reservation.", ct);
            await tx.CommitAsync(ct);
            return FrontDeskOperationResult.Ok("Reservation confirmed successfully.", new { regId, status = "reservation" });
        }
        catch (Exception ex)
        {
            try { await tx.RollbackAsync(CancellationToken.None); } catch { }
            _logger.Error(ex, "Confirm provisional reservation failed for hotel {HotelId}, reg {RegId}.", hotelId, regId);
            await _dbLogger.LogExceptionAsync(ex, "Front Desk Calendar", "Confirm Reservation", hotelId, userId, userName, ip, ct);
            return FrontDeskOperationResult.Fail("Unable to confirm the reservation. " + ex.Message);
        }
    }

    public async Task<FrontDeskOperationResult> DirectCheckInAsync(
        string hotelId, string hotelName, string userId, string userName, string ip,
        FrontDeskDirectCheckInRequest request, CancellationToken ct = default)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.RegId))
            return FrontDeskOperationResult.Fail("Invalid check-in request.");

        var regId = NormalizeRegId(request.RegId);
        try
        {
            var state = await _checkInService.GetReservationStateAsync(
                hotelId, hotelName, userId, userName, regId, ct);

            if (state == null || string.IsNullOrWhiteSpace(state.ReservationId))
                return FrontDeskOperationResult.Fail("Reservation was not found.");

            // WebForms CHECK-IN NOW is room-specific. Only the room bar selected by
            // the user is checked in; other rooms under the same reservation stay unchanged.
            var selected = state.Charges
                .Where(x => x.Description.Equals("Room Rent", StringComparison.OrdinalIgnoreCase))
                .Where(x => x.ReservationStatus.Equals("reservation", StringComparison.OrdinalIgnoreCase))
                .Where(x => request.PaymentId <= 0 || x.Id == request.PaymentId)
                .ToList();

            if (selected.Count == 0)
                return FrontDeskOperationResult.Fail("The selected room is no longer waiting for check-in. Please refresh the calendar.");

            if (request.PaymentId <= 0)
                selected = selected.Take(1).ToList();

            var save = new SaveCheckInRequest
            {
                Guest = state.Guest,
                SelectedChargeIds = selected.Select(x => x.Id).ToList(),
                SelectedRoomNos = selected
                    .Select(x => (x.RoomNo ?? string.Empty).Trim())
                    .Where(x => x.Length > 0 && !x.Equals("UNASSIGNED", StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList(),
                PaymentMethod = state.Totals?.PaymentMethod ?? string.Empty,
                PaidAmount = 0m,
                RoomSecurity = 0m,
                CompleteCheckIn = true,
                SaveAndPrint = false,
                PostAndPrint = false
            };

            var result = await _checkInService.SaveGuestAndCheckInAsync(
                hotelId, userId, userName, ip, save, ct);

            // CheckInService already writes the committed CHECK IN event to Reserv_log.
            // Do not add a second event merely because it was initiated via the calendar.

            return result.Success
                ? FrontDeskOperationResult.Ok(result.Message, new { result.RegId, result.Id, result.RedirectUrl })
                : FrontDeskOperationResult.Fail(result.Message, result.Data);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Direct calendar check-in failed for hotel {HotelId}, reg {RegId}.", hotelId, regId);
            await _dbLogger.LogExceptionAsync(ex, "Front Desk Calendar", "Direct Check-In", hotelId, userId, userName, ip, ct);
            return FrontDeskOperationResult.Fail("Unable to check in the selected room. " + ex.Message);
        }
    }

    public async Task<FrontDeskOperationResult> PrepareEmailComposerAsync(
        string hotelId, string userId, string baseUrl, FrontDeskEmailPrepareRequest request, CancellationToken ct = default, bool isCouncil = false)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.RegId))
            return FrontDeskOperationResult.Fail("Reservation reference is missing.");

        var regId = NormalizeRegId(request.RegId);
        var paymentMode = string.Equals(request.PaymentMode, "hold", StringComparison.OrdinalIgnoreCase)
            ? "hold"
            : "charge";
        var reservationSource = string.Equals(request.Source, "GI", StringComparison.OrdinalIgnoreCase)
            ? "GI"
            : "NR";

        try
        {
            decimal due = 0m;
            string guestName = "Guest";
            string email = string.Empty;

            await using (var cn = new SqlConnection(_connectionString))
            {
                await cn.OpenAsync(ct);

                await using (var summary = new SqlCommand(@"
SELECT TOP (1) ISNULL(TRY_CONVERT(decimal(18,2),remaining_amount),0)
FROM dbo.PaymentsUpdateTB
WHERE hotel_id=@hotel AND reg_id=@reg;", cn))
                {
                    summary.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                    summary.Parameters.Add("@reg", SqlDbType.VarChar, 100).Value = regId;
                    var raw = await summary.ExecuteScalarAsync(ct);
                    if (raw != null && raw != DBNull.Value)
                        decimal.TryParse(Convert.ToString(raw, CultureInfo.InvariantCulture),
                            NumberStyles.Any, CultureInfo.InvariantCulture, out due);
                }

                await using (var guest = new SqlCommand(@"
SELECT TOP (1) fullname,email
FROM
(
    SELECT 0 AS priority,
           LTRIM(RTRIM(ISNULL(GuestName,'') + ' ' + ISNULL(LastName,''))) AS fullname,
           ISNULL(Email,'') AS email
    FROM dbo.GuestInformationLogTB
    WHERE hotel_id=@hotel AND reg_id=@reg

    UNION ALL

    SELECT 1 AS priority,
           LTRIM(RTRIM(ISNULL(GuestName,'') + ' ' + ISNULL(LastName,''))) AS fullname,
           ISNULL(Email,'') AS email
    FROM dbo.NewReservationsTB
    WHERE hotel_id=@hotel AND reg_id=@reg
) q
ORDER BY priority;", cn))
                {
                    guest.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                    guest.Parameters.Add("@reg", SqlDbType.VarChar, 100).Value = regId;
                    await using var rd = await guest.ExecuteReaderAsync(ct);
                    if (await rd.ReadAsync(ct))
                    {
                        guestName = string.IsNullOrWhiteSpace(S(rd, "fullname")) ? "Guest" : S(rd, "fullname");
                        email = S(rd, "email");
                    }
                }

            }

            // Email is available even when there is no outstanding balance.
            // Only the Payment Link template depends on a positive balance.
            // WebForms parity: the email composer does not create a Stripe Checkout
            // session up front. It sends the legacy PayNow.aspx URL, which creates the
            // checkout session only when the guest opens the payment page.
            var root = (baseUrl ?? string.Empty).TrimEnd('/');
            var paymentUrl = string.Empty;

            var linkAmount = request.Amount.GetValueOrDefault() > 0m
                ? Math.Round(request.Amount.GetValueOrDefault(), 2)
                : Math.Round(due, 2);

            if (due > 0m && linkAmount > due + 0.005m)
                return FrontDeskOperationResult.Fail("Payment amount cannot exceed the outstanding balance.");

            if (linkAmount > 0m)
            {
                paymentUrl = $"{root}/PayNow.aspx?" +
                    $"reg_id={B64UrlEncode(regId)}&" +
                    $"hotel_id={B64UrlEncode(hotelId)}&" +
                    $"name={B64UrlEncode(guestName)}&" +
                    $"amount={B64UrlEncode(linkAmount.ToString(CultureInfo.InvariantCulture))}&" +
                    $"arrival={B64UrlEncode(string.Empty)}&" +
                    $"depart={B64UrlEncode(string.Empty)}&" +
                    $"src={B64UrlEncode(reservationSource)}&" +
                    $"userid={B64UrlEncode(userId ?? string.Empty)}&" +
                    $"payment_mode={Uri.EscapeDataString(paymentMode)}";
            }

            var invoiceUrl = $"{root}/InvoiceRecieving.aspx?hotel_id={B64UrlEncode(hotelId)}&reg_id={B64UrlEncode(regId)}";
            // The WebForms calendar currently uses the same invoice receiving URL for the
            // Invoice Link and Invoice PDF tabs, so keep that parity here.
            var invoicePdfUrl = invoiceUrl;

            var genericMessage =
$@"Hello {guestName},

";

            var paymentMessage = linkAmount > 0m
                ? (paymentMode == "hold"
                    ? $@"Hello {guestName},

Please use the secure link below to authorize {linkAmount:0.00} on your card. This is an authorization hold only; the hotel may capture it later:

{paymentUrl}

Thank you."
                    : $@"Hello {guestName},

Please use the secure payment link below to complete your payment:

{paymentUrl}

Thank you.")
                : genericMessage;

            var invoiceMessage = due > 0m
                ? $@"Hello {guestName},

Please find your invoice at the link below:

{invoiceUrl}

If you wish to pay online, you can use the secure payment link:

{paymentUrl}

Thank you."
                : $@"Hello {guestName},

Please find your invoice at the link below:

{invoiceUrl}

Thank you.";

            var invoicePdfMessage =
$@"Hello {guestName},

Please download your invoice PDF from below:

{invoicePdfUrl}

Thank you.";

            // A confirmation-specific error must not prevent the other four email types.
            var confirmationSubject = string.Empty;
            var confirmationHtml = string.Empty;
            var confirmationVersion = string.Empty;
            var confirmationError = string.Empty;
            try
            {
                var confirmation = await BuildCalendarConfirmationAsync(hotelId, userId, regId, isCouncil, ct);
                confirmationError = confirmation.Error;
                if (confirmationError.Length == 0)
                {
                    confirmationSubject = confirmation.Subject;
                    confirmationVersion = CalendarConfirmationEditor.Version(confirmation.Html, confirmation.Subject);
                    confirmationHtml = CalendarConfirmationEditor.Preview(confirmation.Html);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.Error(ex, "Calendar confirmation preview preparation failed for {RegId}.", regId);
                confirmationSubject = string.Empty;
                confirmationHtml = string.Empty;
                confirmationVersion = string.Empty;
                await _dbLogger.LogExceptionAsync(ex, "Front Desk Calendar", "Prepare Confirmation Email", hotelId, userId, userId, string.Empty, ct);
                confirmationError = ex is SqlException sqlError
                    ? $"Unable to load confirmation booking details (SQL error {sqlError.Number}). Retry or ask your administrator to check the calendar error log."
                    : "Unable to prepare the confirmation template. Retry or ask your administrator to check the calendar error log.";
            }

            // Do not disclose the audit to users who cannot access this confirmation.
            var confirmationAudit = confirmationHtml.Length > 0
                ? await ReadConfirmationSendStatusAsync(hotelId, regId, ct)
                : (Status: "unavailable", Sender: string.Empty, SentAt: string.Empty);

            if (confirmationHtml.Length > 0)
                confirmationHtml = CalendarConfirmationEditor.AddManualSendIndicator(confirmationHtml,
                    confirmationAudit.Status, confirmationAudit.Sender, confirmationAudit.SentAt);

            return FrontDeskOperationResult.Ok("Email composer ready.", new FrontDeskEmailComposerDto
            {
                RegId = regId,
                GuestName = guestName,
                Email = email,
                GenericMessage = genericMessage,
                ConfirmationHtml = confirmationHtml,
                ConfirmationSubject = confirmationSubject,
                ConfirmationVersion = confirmationVersion,
                ConfirmationError = confirmationError,
                ConfirmationSendStatus = confirmationAudit.Status,
                ConfirmationSentBy = confirmationAudit.Sender,
                ConfirmationSentAt = confirmationAudit.SentAt,
                PaymentUrl = paymentUrl,
                InvoiceUrl = invoiceUrl,
                InvoicePdfUrl = invoicePdfUrl,
                PaymentMessage = paymentMessage,
                InvoiceMessage = invoiceMessage,
                InvoicePdfMessage = invoicePdfMessage
            });
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Calendar email composer preparation failed for {RegId}.", regId);
            await _dbLogger.LogExceptionAsync(ex, "Front Desk Calendar", "Prepare Email", hotelId, userId, userId, string.Empty, ct);
            return FrontDeskOperationResult.Fail("Unable to prepare the email. " + ex.Message);
        }
    }

    private async Task<(string Status, string Sender, string SentAt)> ReadConfirmationSendStatusAsync(
        string hotelId, string regId, CancellationToken ct)
    {
        // Manual confirmation sends are logged after SMTP accepts the message.
        // The timestamps in Reserv_log are already in the hotel's local time.
        try
        {
            await using var cn = new SqlConnection(_connectionString);
            await cn.OpenAsync(ct);
            await using var cmd = new SqlCommand(@"
SELECT TOP (1)
       COALESCE(NULLIF(LTRIM(RTRIM(CONVERT(nvarchar(150), r.username))), ''),
                NULLIF(LTRIM(RTRIM(CONVERT(nvarchar(100), r.user_id))), ''), 'Unknown user') AS sender,
       TRY_CONVERT(datetime2, r.createdat) AS sent_at
FROM dbo.Reserv_log AS r
WHERE r.hotel_id = @hotel AND r.reg_id = @reg
  AND r.status = 'SEND CONFIRMATION EMAIL'
ORDER BY TRY_CONVERT(datetime2, r.createdat) DESC, r.username DESC, r.user_id DESC;", cn) { CommandTimeout = 5 };
            cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 100).Value = hotelId;
            cmd.Parameters.Add("@reg", SqlDbType.VarChar, 100).Value = regId;
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            if (!await rd.ReadAsync(ct)) return ("not-recorded", "", "");
            var sentAt = rd["sent_at"] is DateTime stamp
                ? stamp.ToString("dd MMM yyyy, HH:mm", CultureInfo.InvariantCulture) : string.Empty;
            return ("sent", S(rd, "sender"), sentAt);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // An unavailable audit must never block email or be presented as not sent.
            _logger.Error(ex, "Calendar confirmation send status lookup failed for {RegId}.", regId);
            return ("unavailable", "", "");
        }
    }

    // Rebuild the trusted default template for preview and again before sending edited text.
    // Use only room-rent charges, matching the booking total sent on creation.
    private async Task<(string Subject, string Html, string Error)> BuildCalendarConfirmationAsync(
        string hotelId, string userId, string regId, bool isCouncil, CancellationToken ct)
    {
        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        const string sql = @"
SELECT TOP (1) fullname, res_status
FROM (
    SELECT 0 AS priority, id, LTRIM(RTRIM(CONCAT(GuestName,' ',LastName))) AS fullname, res_status
    FROM dbo.GuestInformationLogTB WHERE hotel_id=@hotel AND reg_id=@reg
    UNION ALL
    SELECT 1 AS priority, id, LTRIM(RTRIM(CONCAT(GuestName,' ',LastName))) AS fullname, res_status
    FROM dbo.NewReservationsTB WHERE hotel_id=@hotel AND reg_id=@reg
) g ORDER BY priority, id DESC;

SELECT TOP (1) name, currency FROM dbo.HotelsSignUpTB WHERE hotel_id=@hotel;

SELECT ISNULL(p.[Type],'') AS category, ISNULL(p.rateplanname,'') AS planname,
       ISNULL(p.room_no,'') AS room_no, LOWER(LTRIM(RTRIM(ISNULL(p.res_status,'')))) AS status,
       COALESCE(TRY_CONVERT(date,p.ArrivalDate,110),TRY_CONVERT(date,p.ArrivalDate,23),TRY_CONVERT(date,p.ArrivalDate,103),TRY_CONVERT(date,p.ArrivalDate)) AS arrival,
       COALESCE(TRY_CONVERT(date,p.DepartureDate,110),TRY_CONVERT(date,p.DepartureDate,23),TRY_CONVERT(date,p.DepartureDate,103),TRY_CONVERT(date,p.DepartureDate)) AS departure,
       TRY_CONVERT(decimal(18,2),p.totalamount) AS total
FROM dbo.payments p
WHERE p.hotel_id=@hotel AND p.reg_id=@reg AND LTRIM(RTRIM(ISNULL(p.descr,'')))='Room Rent'
  AND LOWER(LTRIM(RTRIM(ISNULL(p.res_status,'')))) IN ('reservation','booked','confirmed','check in','check out','provisional','tentative')
ORDER BY arrival, departure, p.ID;";
        HashSet<string>? allowedRooms = isCouncil
            ? await CouncilRoomAccess.LoadAsync(cn, null, hotelId, userId, ct) : null;
        await using var cmd = new SqlCommand(sql, cn);
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@reg", SqlDbType.VarChar, 100).Value = regId;
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        if (!await rd.ReadAsync(ct)) return ("", "", "Reservation could not be found.");
        var guestName = S(rd, "fullname");
        var masterStatus = S(rd, "res_status").Trim().ToLowerInvariant();
        if (masterStatus is "provisional" or "tentative")
            return ("", "", "Confirm the provisional reservation before sending a confirmation email.");
        if (masterStatus is not ("reservation" or "booked" or "confirmed" or "check in" or "check out"))
            return ("", "", "A confirmation email is not available for this reservation status.");
        if (!await rd.NextResultAsync(ct) || !await rd.ReadAsync(ct))
            return ("", "", "Hotel details could not be found.");
        var hotelName = S(rd, "name");
        var currency = CreateReservationService.NormalizeCurrencyCode(S(rd, "currency"));
        if (!await rd.NextResultAsync(ct)) return ("", "", "Room details could not be found.");
        var rooms = new List<(string Category, string Plan, DateTime Arrival, DateTime Departure)>();
        decimal total = 0m;
        while (await rd.ReadAsync(ct))
        {
            if (allowedRooms != null && !allowedRooms.Contains(S(rd, "room_no").Trim()))
                return ("", "", "You do not have access to all rooms in this reservation.");
            if (S(rd, "status") is "provisional" or "tentative")
                return ("", "", "Confirm the provisional reservation before sending a confirmation email.");
            var arrival = D(rd, "arrival");
            var departure = D(rd, "departure");
            if (!arrival.HasValue || !departure.HasValue || departure.Value <= arrival.Value || rd["total"] == DBNull.Value)
                return ("", "", "Room dates or booking amounts are incomplete. Check the reservation before sending.");
            var category = S(rd, "category");
            var plan = S(rd, "planname");
            rooms.Add((string.IsNullOrWhiteSpace(category) ? "—" : category,
                string.IsNullOrWhiteSpace(plan) ? "—" : plan, arrival.Value, departure.Value));
            total += M(rd, "total");
        }
        if (rooms.Count == 0) return ("", "", "No confirmed room details were found for this reservation.");
        if (string.IsNullOrWhiteSpace(hotelName)) hotelName = "Hotel";
        if (string.IsNullOrWhiteSpace(guestName)) guestName = "Guest";
        var stayDates = $"{rooms.Min(r => r.Arrival):dd MMM yyyy} – {rooms.Max(r => r.Departure):dd MMM yyyy}";
        var rows = string.Concat(rooms.Distinct().Select(r =>
            CreateReservationService.BuildGuestReservationRoomRow(r.Category, r.Plan, r.Arrival, r.Departure)));
        return ($"Your booking is confirmed at {hotelName} – {regId}",
            CalendarConfirmationEditor.PrepareStaffTemplate(
                CreateReservationService.BuildGuestReservationHtml(hotelName, guestName, regId, stayDates, currency, total, rows, false)), "");
    }

    public async Task<FrontDeskOperationResult> SendEmailAsync(
        string hotelId, string userId, string userName, string ip,
        FrontDeskEmailSendRequest request, CancellationToken ct = default, bool isCouncil = false)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.RegId))
            return FrontDeskOperationResult.Fail("Reservation reference is missing.");
        if (string.IsNullOrWhiteSpace(request.Email) ||
            !new System.ComponentModel.DataAnnotations.EmailAddressAttribute().IsValid(request.Email.Trim()))
            return FrontDeskOperationResult.Fail("Enter a valid guest email address.");
        var regId = NormalizeRegId(request.RegId);
        var emailType = (request.EmailType ?? "GEN").Trim().ToUpperInvariant();
        if (emailType is not ("GEN" or "PAY" or "INV" or "INVPDF" or "CONF")) emailType = "GEN";

        var requestUrl = (request.Url ?? string.Empty).Trim();
        if (emailType is "PAY" or "INV" or "INVPDF")
        {
            if (!Uri.TryCreate(requestUrl, UriKind.Absolute, out var url) ||
                (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps))
                return FrontDeskOperationResult.Fail("The email link is invalid.");
        }

        try
        {
            string confirmationSubject = string.Empty, confirmationHtml = string.Empty;
            if (emailType == "CONF")
            {
                var confirmation = await BuildCalendarConfirmationAsync(hotelId, userId, regId, isCouncil, ct);
                if (confirmation.Error.Length > 0) return FrontDeskOperationResult.Fail(confirmation.Error);
                confirmationSubject = (request.ConfirmationSubject ?? string.Empty).Trim();
                if (confirmationSubject.Length == 0 || confirmationSubject.Length > 500 ||
                    confirmationSubject.Any(char.IsControl))
                    return FrontDeskOperationResult.Fail("Enter a valid confirmation email subject.");
                if (!string.Equals(request.ConfirmationVersion,
                    CalendarConfirmationEditor.Version(confirmation.Html, confirmation.Subject), StringComparison.Ordinal))
                    return FrontDeskOperationResult.Fail("The reservation or template has changed. Reopen Send Email to load the current confirmation details.");
                if (!CalendarConfirmationEditor.TryApply(confirmation.Html, request.ConfirmationFields, confirmationSubject, out confirmationHtml))
                    return FrontDeskOperationResult.Fail("The confirmation text is invalid or too long. Reopen Send Email and try again.");
                confirmationHtml = CalendarConfirmationEditor.AddManualSendIndicator(confirmationHtml);
            }
            string fromEmail = string.Empty;
            string fromName = string.Empty;
            string host = string.Empty;
            string smtpUser = string.Empty;
            string encryptedPassword = string.Empty;
            int port = 0;
            bool useSsl = false;

            await using (var cn = new SqlConnection(_connectionString))
            {
                await cn.OpenAsync(ct);
                await using var cmd = new SqlCommand(@"
SELECT TOP (1) FromEmail,FromName,SmtpHost,SmtpPort,UseSsl,SmtpUser,SmtpPassEnc
FROM dbo.EmailSettingsTB
WHERE IsActive=1 AND hotel_id IN (@hotel,'-1')
ORDER BY CASE WHEN hotel_id=@hotel THEN 0 ELSE 1 END, ID DESC;", cn);
                cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                await using var rd = await cmd.ExecuteReaderAsync(ct);
                if (!await rd.ReadAsync(ct))
                    return FrontDeskOperationResult.Fail("No active SMTP configuration was found for this hotel.");

                fromEmail = S(rd, "FromEmail");
                fromName = S(rd, "FromName");
                host = S(rd, "SmtpHost");
                smtpUser = S(rd, "SmtpUser");
                encryptedPassword = S(rd, "SmtpPassEnc");
                port = I(rd, "SmtpPort");
                useSsl = B(rd, "UseSsl");
            }

            if (string.IsNullOrWhiteSpace(fromEmail) || string.IsNullOrWhiteSpace(host) || port <= 0)
                return FrontDeskOperationResult.Fail("SMTP configuration is incomplete.");

            var password = DecryptEmailPassword(encryptedPassword);
            var subject = emailType switch
            {
                "INV" => $"Invoice Link - Reservation {regId}",
                "INVPDF" => $"Invoice PDF - Reservation {regId}",
                "PAY" => $"Payment Link - Reservation {regId}",
                "CONF" => confirmationSubject,
                _ => $"Message - Reservation {regId}"
            };

            var customMessage = (request.Message ?? string.Empty).Trim();
            if (emailType != "CONF" && customMessage.Length == 0)
                return FrontDeskOperationResult.Fail("Email message is required.");

            if ((emailType is "PAY" or "INV" or "INVPDF") &&
                !string.IsNullOrWhiteSpace(requestUrl) &&
                !customMessage.Contains(requestUrl, StringComparison.OrdinalIgnoreCase))
            {
                customMessage += Environment.NewLine + Environment.NewLine + requestUrl;
            }

            var safeMessage = WebUtility.HtmlEncode(customMessage)
                .Replace("\r\n", "<br>", StringComparison.Ordinal)
                .Replace("\n", "<br>", StringComparison.Ordinal);

            using var msg = new MailMessage
            {
                From = new MailAddress(fromEmail, string.IsNullOrWhiteSpace(fromName) ? fromEmail : fromName),
                Subject = subject,
                Body = emailType == "CONF" ? confirmationHtml :
                    $"<div style='font-family:Arial,sans-serif;font-size:14px;line-height:1.6'>{safeMessage}</div>",
                IsBodyHtml = true
            };
            msg.To.Add(request.Email.Trim());

            using var smtp = new SmtpClient(host, port)
            {
                EnableSsl = useSsl,
                Credentials = new NetworkCredential(smtpUser, password),
                DeliveryMethod = SmtpDeliveryMethod.Network,
                Timeout = 30000
            };
            await smtp.SendMailAsync(msg);
            try
            {
                ct.ThrowIfCancellationRequested();
    
                await using (var logCn = new SqlConnection(_connectionString))
                {
                    await logCn.OpenAsync(ct);
                    await InsertLogAsync(logCn, null, hotelId, userId, userName, ip, regId,
                        emailType switch
                        {
                            "PAY" => "SEND PAYMENT LINK",
                            "CONF" => "SEND CONFIRMATION EMAIL",
                            "INV" or "INVPDF" => "SEND INVOICE LINK",
                            _ => "SEND GUEST EMAIL"
                        },
                        $"Sent {emailType} email to {request.Email.Trim()}.", ct);
                }
            }
            catch (Exception auditError) when (emailType == "CONF")
            {
                // SMTP has already accepted the email. Do not report a failed send.
                _logger.Error(auditError, "Confirmation email sent but action logging failed for {RegId}.", regId);
            }

            return FrontDeskOperationResult.Ok(
                emailType == "CONF" ? "Confirmation email sent successfully." :
                emailType == "PAY" ? "Payment link sent successfully." : "Email sent successfully.");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Calendar email send failed for {RegId}.", regId);
            await _dbLogger.LogExceptionAsync(ex, "Front Desk Calendar", "Send Email", hotelId, userId, userName, ip, ct);
            return FrontDeskOperationResult.Fail("Unable to send the email. " + ex.Message);
        }
    }

    public async Task<FrontDeskOperationResult> NoShowAsync(
        string hotelId, string hotelName, string userId, string userName, string ip,
        FrontDeskNoShowRequest request, CancellationToken ct = default)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.RegId))
            return FrontDeskOperationResult.Fail("Reservation ID is required.");

        var regId = NormalizeRegId(request.RegId);
        var today = _hotelClock.GetHotelToday(hotelId);
        DateTime? availabilityStart = null;
        DateTime? availabilityEnd = null;
        string source = string.Empty;
        int sourceId = 0;
        string bookingId = string.Empty;

        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);

        try
        {
            await ReservationChangeAudit.CaptureBeforeAsync(cn, tx, hotelId, regId, ct);
            // The WebForms ReservationList only offers No Show after the arrival date.
            // Validate the same rule on the server so a stale/forged calendar request
            // cannot mark a current or future reservation as a no-show.
            await using (var dateCmd = new SqlCommand(@"
SELECT
    MIN(COALESCE(
        TRY_CONVERT(date,ArrivalDate,110),
        TRY_CONVERT(date,ArrivalDate,23),
        TRY_CONVERT(date,ArrivalDate,101),
        TRY_CONVERT(date,ArrivalDate,103),
        TRY_CONVERT(date,ArrivalDate)
    )) AS ArrivalDate,
    MAX(COALESCE(
        TRY_CONVERT(date,DepartureDate,110),
        TRY_CONVERT(date,DepartureDate,23),
        TRY_CONVERT(date,DepartureDate,101),
        TRY_CONVERT(date,DepartureDate,103),
        TRY_CONVERT(date,DepartureDate)
    )) AS DepartureDate
FROM dbo.payments
WHERE hotel_id=@hotel AND reg_id=@reg
  AND (@paymentId<=0 OR EXISTS
      (SELECT 1 FROM dbo.payments p2
       WHERE p2.hotel_id=@hotel AND p2.reg_id=@reg AND p2.ID=@paymentId
         AND LTRIM(RTRIM(ISNULL(p2.descr,'')))='Room Rent'
         AND LOWER(LTRIM(RTRIM(ISNULL(p2.res_status,''))))='reservation'))
  AND LTRIM(RTRIM(ISNULL(descr,'')))='Room Rent'
  AND LOWER(LTRIM(RTRIM(ISNULL(res_status,''))))='reservation';", cn, tx))
            {
                dateCmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                dateCmd.Parameters.Add("@reg", SqlDbType.VarChar, 100).Value = regId;
                dateCmd.Parameters.Add("@paymentId", SqlDbType.Int).Value = request.PaymentId;
                await using var rd = await dateCmd.ExecuteReaderAsync(ct);
                if (await rd.ReadAsync(ct))
                {
                    if (!rd.IsDBNull(0)) availabilityStart = Convert.ToDateTime(rd.GetValue(0), CultureInfo.InvariantCulture).Date;
                    if (!rd.IsDBNull(1)) availabilityEnd = Convert.ToDateTime(rd.GetValue(1), CultureInfo.InvariantCulture).Date;
                }
            }

            if (!availabilityStart.HasValue)
            {
                await tx.RollbackAsync(ct);
                return FrontDeskOperationResult.Fail("This reservation is no longer available for No Show.");
            }

            if (availabilityStart.Value >= today)
            {
                await tx.RollbackAsync(ct);
                return FrontDeskOperationResult.Fail("No Show is only available after the reservation arrival date.");
            }

            // Calendar guest display already gives GuestInformationLogTB precedence over
            // NewReservationsTB. Use the same source preference, then mirror the WebForms
            // NoShow archive/delete behaviour for that source row.
            await using (var sourceCmd = new SqlCommand(@"
SELECT TOP (1) src,id,ISNULL(booking_id,'') AS booking_id
FROM
(
    SELECT 'GI' AS src,id,booking_id,1 AS source_order
    FROM dbo.GuestInformationLogTB
    WHERE hotel_id=@hotel AND reg_id=@reg
      AND LOWER(LTRIM(RTRIM(ISNULL(res_status,''))))='reservation'

    UNION ALL

    SELECT 'NR' AS src,id,booking_id,2 AS source_order
    FROM dbo.NewReservationsTB
    WHERE hotel_id=@hotel AND reg_id=@reg
      AND LOWER(LTRIM(RTRIM(ISNULL(res_status,''))))='reservation'
) s
ORDER BY source_order,id DESC;", cn, tx))
            {
                sourceCmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                sourceCmd.Parameters.Add("@reg", SqlDbType.VarChar, 100).Value = regId;
                await using var rd = await sourceCmd.ExecuteReaderAsync(ct);
                if (await rd.ReadAsync(ct))
                {
                    source = Convert.ToString(rd["src"], CultureInfo.InvariantCulture) ?? string.Empty;
                    sourceId = Convert.ToInt32(rd["id"], CultureInfo.InvariantCulture);
                    bookingId = Convert.ToString(rd["booking_id"], CultureInfo.InvariantCulture)?.Trim() ?? string.Empty;
                }
            }

            if (sourceId <= 0 || (source != "GI" && source != "NR"))
            {
                await tx.RollbackAsync(ct);
                return FrontDeskOperationResult.Fail("The active reservation record could not be found for No Show.");
            }

            var archiveSql = source == "GI" ? @"
INSERT INTO dbo.NoShowTB (
  reg_id, GuestName, LastName, gender, ArrivalDate, dept_date, DOB, Address, Country,
  City, Email, PhoneNo, Agency, Status, shift, date, cb_status, res_status, cnic, visa,
  number_of_adult, adult_male, adult_female, number_of_minor, minor_male, minor_female,
  advance_paid, total_amount, payment_method, hotel_id, user_id, systemUser, systemName,
  ipAddress, council_id, room_category, room_no, reason, booking_id, isupdateavailibilty,
  noofrooms, iscouncilreservationaccepted
)
SELECT
  reg_id, GuestName, LastName, gender, ArrivalDate, DepartureDate, DOB, Address, Country,
  City, Email, PhoneNo, Agency, Status, shift, date, cb_status, res_status, cnic, VisaPassportNo,
  NumberOfAdults, adult_male, adult_female, NumberOfMinors, minor_male, minor_female,
  advance_paid, total_amount, payment_method, hotel_id, user_id, systemUser, systemName,
  ipAddress, council_id, room_category, room_no, reason, booking_id, isupdateavailibilty,
  noofrooms, iscouncilreservationaccepted
FROM dbo.GuestInformationLogTB
WHERE id=@id AND hotel_id=@hotel;" : @"
INSERT INTO dbo.NoShowTB (
  reg_id, GuestName, LastName, gender, ArrivalDate, dept_date, DOB, Address, Country,
  City, Email, PhoneNo, Agency, Status, shift, date, cb_status, res_status, cnic, visa,
  number_of_adult, adult_male, adult_female, number_of_minor, minor_male, minor_female,
  advance_paid, total_amount, payment_method, hotel_id, user_id, systemUser, systemName,
  ipAddress, council_id, room_category, room_no, reason, booking_id, isupdateavailibilty,
  noofrooms, iscouncilreservationaccepted
)
SELECT
  reg_id, GuestName, LastName, gender, ArrivalDate, dept_date, DOB, Address, Country,
  City, Email, PhoneNo, Agency, Status, shift, date, cb_status, res_status, cnic, visa,
  number_of_adult, adult_male, adult_female, number_of_minor, minor_male, minor_female,
  advance_paid, total_amount, payment_method, hotel_id, user_id, systemUser, systemName,
  ipAddress, council_id, room_category, room_no, reason, booking_id, isupdateavailibilty,
  noofrooms, iscouncilreservationaccepted
FROM dbo.NewReservationsTB
WHERE id=@id AND hotel_id=@hotel;";

            int archived;
            await using (var archiveCmd = new SqlCommand(archiveSql, cn, tx))
            {
                archiveCmd.Parameters.Add("@id", SqlDbType.Int).Value = sourceId;
                archiveCmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                archived = await archiveCmd.ExecuteNonQueryAsync(ct);
            }

            if (archived <= 0)
            {
                await tx.RollbackAsync(ct);
                return FrontDeskOperationResult.Fail("The reservation could not be archived as No Show.");
            }

            var deleteSql = source == "GI"
                ? "DELETE FROM dbo.GuestInformationLogTB WHERE id=@id AND hotel_id=@hotel;"
                : "DELETE FROM dbo.NewReservationsTB WHERE id=@id AND hotel_id=@hotel;";
            await using (var deleteCmd = new SqlCommand(deleteSql, cn, tx))
            {
                deleteCmd.Parameters.Add("@id", SqlDbType.Int).Value = sourceId;
                deleteCmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                await deleteCmd.ExecuteNonQueryAsync(ct);
            }

            // WebForms removes the master reservation row. The MVC calendar is rendered
            // from payments, so mark its active reservation rows No Show as the equivalent
            // visibility/status change instead of leaving the booking bar on the calendar.
            int changedRows;
            await using (var statusCmd = new SqlCommand(@"
UPDATE dbo.payments
SET res_status='no show'
WHERE hotel_id=@hotel AND reg_id=@reg
  AND LOWER(LTRIM(RTRIM(ISNULL(res_status,''))))='reservation';", cn, tx))
            {
                statusCmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                statusCmd.Parameters.Add("@reg", SqlDbType.VarChar, 100).Value = regId;
                changedRows = await statusCmd.ExecuteNonQueryAsync(ct);
            }

            if (changedRows <= 0)
            {
                await tx.RollbackAsync(ct);
                return FrontDeskOperationResult.Fail("This reservation is no longer available for No Show.");
            }

            await InsertLogAsync(cn, tx, hotelId, userId, userName, ip, regId,
                "NO SHOW", $"Reservation marked No Show. Source: {source}.", ct);

            await tx.CommitAsync(ct);

            if (availabilityStart.HasValue && availabilityEnd.HasValue)
                QueueAvailability(hotelId, hotelName, userId, userName, ip,
                    availabilityStart.Value, availabilityEnd.Value, "0");

            var channelWarning = await ReportNoShowToChannexAsync(hotelId, bookingId, ct);
            return FrontDeskOperationResult.Ok(channelWarning.Length == 0
                ? "Reservation marked as No Show successfully."
                : "Reservation marked as No Show successfully. " + channelWarning);
        }
        catch (Exception ex)
        {
            try { await tx.RollbackAsync(ct); } catch { }
            _logger.Error(ex, "Unable to mark reservation {RegId} as No Show.", regId);
            await _dbLogger.LogExceptionAsync(ex, "Front Desk Calendar", "No Show", hotelId, userId, userName, ip, ct);
            return FrontDeskOperationResult.Fail("Unable to mark reservation as No Show. " + ex.Message);
        }
    }

    private async Task<string> ReportNoShowToChannexAsync(string hotelId, string bookingId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(bookingId) || bookingId.Equals("N/A", StringComparison.OrdinalIgnoreCase))
            return string.Empty;

        try
        {
            var context = await LoadNoShowChannelContextAsync(hotelId, ct);
            if (context == null) return string.Empty;

            var http = _httpClientFactory.CreateClient("ChannelManager");
            using var message = new HttpRequestMessage(
                HttpMethod.Post,
                $"{context.Value.BaseUrl.TrimEnd('/')}/api/v1/bookings/{Uri.EscapeDataString(bookingId.Trim())}/no_show");
            message.Headers.TryAddWithoutValidation("user-api-key", context.Value.ApiKey);
            message.Headers.Accept.ParseAdd("application/json");
            message.Content = new StringContent(
                "{\"no_show_report\":{\"waived_fees\":false}}",
                Encoding.UTF8,
                "application/json");

            using var response = await http.SendAsync(message, ct);
            if (response.IsSuccessStatusCode) return string.Empty;

            _logger.Warning("Channex No Show report failed for {BookingId}: {StatusCode}.",
                bookingId, (int)response.StatusCode);
            return "The local No Show was saved, but the channel manager did not confirm the update.";
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Channex No Show report failed for booking {BookingId}.", bookingId);
            return "The local No Show was saved, but the channel manager update could not be completed.";
        }
    }

    private async Task<(string BaseUrl, string ApiKey)?> LoadNoShowChannelContextAsync(
        string hotelId, CancellationToken ct)
    {
        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);

        bool useApp = false;
        await using (var modeCmd = new SqlCommand(@"
SELECT TOP (1) ISNULL(channexstaging,0)
FROM dbo.HotelsSignUpTB
WHERE hotel_id=@hotel;", cn))
        {
            modeCmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            var raw = await modeCmd.ExecuteScalarAsync(ct);
            if (raw != null && raw != DBNull.Value)
                useApp = Convert.ToBoolean(raw, CultureInfo.InvariantCulture);
        }

        var channelName = useApp ? "app" : "staging";
        string baseUrl;
        await using (var linkCmd = new SqlCommand(
            "SELECT TOP (1) link FROM dbo.channexlink WHERE channelname=@channel;", cn))
        {
            linkCmd.Parameters.Add("@channel", SqlDbType.VarChar, 50).Value = channelName;
            baseUrl = Convert.ToString(await linkCmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture)?.Trim() ?? string.Empty;
        }

        if (baseUrl.Length == 0) return null;

        string apiKey = string.Empty;
        await using (var keyCmd = new SqlCommand(
            "SELECT TOP (1) apikey,username FROM dbo.channelmanagerapikey ORDER BY id DESC;", cn))
        await using (var rd = await keyCmd.ExecuteReaderAsync(ct))
        {
            if (await rd.ReadAsync(ct))
            {
                apiKey = baseUrl.TrimEnd('/').Equals("https://app.channex.io", StringComparison.OrdinalIgnoreCase)
                    ? Convert.ToString(rd["apikey"], CultureInfo.InvariantCulture)?.Trim() ?? string.Empty
                    : Convert.ToString(rd["username"], CultureInfo.InvariantCulture)?.Trim() ?? string.Empty;
            }
        }

        return apiKey.Length == 0 ? null : (baseUrl, apiKey);
    }

    public async Task<FrontDeskOperationResult> CancelReservationAsync(
        string hotelId, string hotelName, string userId, string userName, string ip,
        FrontDeskCancelReservationRequest request, CancellationToken ct = default)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.RegId))
            return FrontDeskOperationResult.Fail("Reservation ID is required.");

        var reason = (request.Reason ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(reason))
            return FrontDeskOperationResult.Fail("Cancellation reason is required.");

        var regId = NormalizeRegId(request.RegId);
        DateTime? availabilityStart = null;
        DateTime? availabilityEnd = null;

        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);

        try
        {
            await ReservationChangeAudit.CaptureBeforeAsync(cn, tx, hotelId, regId, ct);
            // Keep the same cancellation audit/history behaviour as the WebForms calendar:
            // copy the active guest/reservation record to CancelledReservationsTB with the
            // entered reason before removing the master row. The payments rows are also
            // marked cancelled because the MVC calendar renders room-level stays from payments.
            await using (var dateCmd = new SqlCommand(@"
SELECT
    MIN(COALESCE(
        TRY_CONVERT(date,ArrivalDate,110),
        TRY_CONVERT(date,ArrivalDate,23),
        TRY_CONVERT(date,ArrivalDate,101),
        TRY_CONVERT(date,ArrivalDate,103),
        TRY_CONVERT(date,ArrivalDate)
    )) AS ArrivalDate,
    MAX(COALESCE(
        TRY_CONVERT(date,DepartureDate,110),
        TRY_CONVERT(date,DepartureDate,23),
        TRY_CONVERT(date,DepartureDate,101),
        TRY_CONVERT(date,DepartureDate,103),
        TRY_CONVERT(date,DepartureDate)
    )) AS DepartureDate
FROM dbo.payments
WHERE hotel_id=@hotel AND reg_id=@reg
  AND LTRIM(RTRIM(ISNULL(descr,'')))='Room Rent'
  AND LOWER(LTRIM(RTRIM(ISNULL(res_status,'')))) IN ('reservation','provisional','tentative');", cn, tx))
            {
                dateCmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                dateCmd.Parameters.Add("@reg", SqlDbType.VarChar, 100).Value = regId;
                await using var rd = await dateCmd.ExecuteReaderAsync(ct);
                if (await rd.ReadAsync(ct))
                {
                    if (!rd.IsDBNull(0)) availabilityStart = Convert.ToDateTime(rd.GetValue(0), CultureInfo.InvariantCulture).Date;
                    if (!rd.IsDBNull(1)) availabilityEnd = Convert.ToDateTime(rd.GetValue(1), CultureInfo.InvariantCulture).Date;
                }
            }

            int archived = 0;

            await using (var archiveGuest = new SqlCommand(@"
INSERT INTO dbo.CancelledReservationsTB (
  reg_id, GuestName, LastName, gender, ArrivalDate, dept_date, DOB, Address, Country,
  City, Email, PhoneNo, Agency, Status, shift, cb_status, res_status, cnic, visa,
  number_of_adult, adult_male, adult_female, number_of_minor, minor_male, minor_female,
  advance_paid, total_amount, payment_method, hotel_id, user_id, systemUser, systemName,
  ipAddress, council_id, room_category, room_no, reason, booking_id, isupdateavailibilty,
  noofrooms, iscouncilreservationaccepted, rateplanname
)
SELECT
  reg_id, GuestName, LastName, gender, ArrivalDate, DepartureDate, DOB, Address, Country,
  City, Email, PhoneNo, Agency, Status, shift, cb_status, res_status, cnic, VisaPassportNo,
  NumberOfAdults, adult_male, adult_female, NumberOfMinors, minor_male, minor_female,
  advance_paid, total_amount, payment_method, hotel_id, @userid, systemUser, systemName,
  ipAddress, council_id, room_category, room_no, @reason, booking_id, isupdateavailibilty,
  noofrooms, iscouncilreservationaccepted, rateplanname
FROM dbo.GuestInformationLogTB
WHERE reg_id=@reg AND hotel_id=@hotel;", cn, tx))
            {
                archiveGuest.Parameters.Add("@reg", SqlDbType.VarChar, 100).Value = regId;
                archiveGuest.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                archiveGuest.Parameters.Add("@reason", SqlDbType.VarChar, 500).Value = reason;
                archiveGuest.Parameters.Add("@userid", SqlDbType.VarChar, 100).Value = userId ?? string.Empty;
                archived += await archiveGuest.ExecuteNonQueryAsync(ct);
            }

            await using (var archiveReservation = new SqlCommand(@"
INSERT INTO dbo.CancelledReservationsTB (
  reg_id, GuestName, LastName, gender, ArrivalDate, dept_date, DOB, Address, Country,
  City, Email, PhoneNo, Agency, Status, shift, cb_status, res_status, cnic, visa,
  number_of_adult, adult_male, adult_female, number_of_minor, minor_male, minor_female,
  advance_paid, total_amount, payment_method, hotel_id, user_id, systemUser, systemName,
  ipAddress, council_id, room_category, room_no, reason, booking_id, isupdateavailibilty,
  noofrooms, iscouncilreservationaccepted, rateplanname
)
SELECT
  reg_id, GuestName, LastName, gender, ArrivalDate, dept_date, DOB, Address, Country,
  City, Email, PhoneNo, Agency, Status, shift, cb_status, res_status, cnic, visa,
  number_of_adult, adult_male, adult_female, number_of_minor, minor_male, minor_female,
  advance_paid, total_amount, payment_method, hotel_id, @userid, systemUser, systemName,
  ipAddress, council_id, room_category, room_no, @reason, booking_id, isupdateavailibilty,
  noofrooms, iscouncilreservationaccepted, rateplanname
FROM dbo.NewReservationsTB
WHERE reg_id=@reg AND hotel_id=@hotel;", cn, tx))
            {
                archiveReservation.Parameters.Add("@reg", SqlDbType.VarChar, 100).Value = regId;
                archiveReservation.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                archiveReservation.Parameters.Add("@reason", SqlDbType.VarChar, 500).Value = reason;
                archiveReservation.Parameters.Add("@userid", SqlDbType.VarChar, 100).Value = userId ?? string.Empty;
                archived += await archiveReservation.ExecuteNonQueryAsync(ct);
            }

            int cancelledRows;
            await using (var cancelPayments = new SqlCommand(@"
UPDATE dbo.payments
SET res_status='cancelled'
WHERE hotel_id=@hotel AND reg_id=@reg
  AND LOWER(LTRIM(RTRIM(ISNULL(res_status,'')))) IN ('reservation','provisional','tentative');", cn, tx))
            {
                cancelPayments.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                cancelPayments.Parameters.Add("@reg", SqlDbType.VarChar, 100).Value = regId;
                cancelledRows = await cancelPayments.ExecuteNonQueryAsync(ct);
            }

            if (cancelledRows <= 0 && archived <= 0)
            {
                await tx.RollbackAsync(ct);
                return FrontDeskOperationResult.Fail("Reservation could not be cancelled in its current status.");
            }

            await using (var deleteMaster = new SqlCommand(@"
DELETE FROM dbo.GuestInformationLogTB WHERE reg_id=@reg AND hotel_id=@hotel;
DELETE FROM dbo.NewReservationsTB      WHERE reg_id=@reg AND hotel_id=@hotel;", cn, tx))
            {
                deleteMaster.Parameters.Add("@reg", SqlDbType.VarChar, 100).Value = regId;
                deleteMaster.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                await deleteMaster.ExecuteNonQueryAsync(ct);
            }

            await InsertLogAsync(cn, tx, hotelId, userId, userName, ip, regId,
                "CANCEL RESERVATION", $"Reason: {reason}", ct);

            await tx.CommitAsync(ct);

            // The booking is already committed as cancelled. Reconcile Yield after
            // commit so occupancy is re-read from the remaining active reservations.
            // Only Yield-owned rates on affected stay nights can be restored; other
            // reservation and cancellation operations are unchanged.
            var yieldWarning = string.Empty;
            if (cancelledRows > 0 && availabilityStart.HasValue && availabilityEnd.HasValue)
            {
                try
                {
                    await _yieldManagementService.RestoreAfterReservationCancellationAsync(
                        hotelId, availabilityStart.Value, availabilityEnd.Value,
                        userId, userName, ip, ct);
                }
                catch (Exception yieldEx)
                {
                    _logger.Error(yieldEx,
                        "Reservation {RegId} was cancelled, but Yield rate reversal failed.", regId);
                    yieldWarning = " Reservation was cancelled, but automatic Yield rate restoration failed; please review affected rates.";
                }
            }

            if (availabilityStart.HasValue && availabilityEnd.HasValue)
                QueueAvailability(hotelId, hotelName, userId, userName, ip,
                    availabilityStart.Value, availabilityEnd.Value, "0");

            return FrontDeskOperationResult.Ok("Reservation cancelled successfully." + yieldWarning);
        }
        catch (Exception ex)
        {
            try { await tx.RollbackAsync(ct); } catch { }
            _logger.Error(ex, "Unable to cancel reservation {RegId}.", regId);
            await _dbLogger.LogExceptionAsync(ex, "Front Desk Calendar", "Cancel Reservation", hotelId, userId, userName, ip, ct);
            return FrontDeskOperationResult.Fail("Unable to cancel reservation. " + ex.Message);
        }
    }

    private async Task<FrontDeskOperationResult> SaveBlockInternalAsync(
        string hotelId, string hotelName, string userId, string userName, string ip,
        FrontDeskRoomBlockRequest request, int? blockId, CancellationToken ct)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.RoomNo) || string.IsNullOrWhiteSpace(request.Reason))
            return FrontDeskOperationResult.Fail("Room and reason are required.");
        if (request.EndDate.Date < request.StartDate.Date) return FrontDeskOperationResult.Fail("End date cannot be before start date.");

        var start = request.StartDate.Date;
        var end = request.EndDate.Date;
        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        try
        {
            var conflict = await FindBlockConflictAsync(cn, tx, hotelId, request.RoomNo, start, end, blockId, ct);
            if (conflict.Length > 0)
                return FrontDeskOperationResult.Fail("This room is already blocked in the selected date range.", new { conflictInfo = conflict });
            conflict = await FindBookingConflictAsync(cn, tx, hotelId, request.RoomNo, start, end.AddDays(1), 0, ct);
            if (conflict.Length > 0)
                return FrontDeskOperationResult.Fail("This room already has a reservation/check-in in the selected date range.", new { conflictInfo = conflict });

            // RoomBlocksTB.RoomID is required in several legacy property databases.
            // Resolve the actual legacy room identifier from RoomsTB when such a column
            // exists; otherwise fall back to room_no.  This avoids both the old
            // "Invalid column name ID" error and NULL RoomID inserts.
            var legacyRoomId = await ResolveRoomBlockRoomIdAsync(cn, tx, hotelId, request.RoomNo, ct);

            int savedBlockId;
            if (blockId.HasValue && blockId.Value > 0)
            {
                await using var cmd = new SqlCommand(@"
UPDATE dbo.RoomBlocksTB
SET BlockStartDate=@start,BlockEndDate=@end,Reason=@reason,IsActive=1,username=@username,userid=@userid
WHERE HotelID=@hotel AND BlockID=@id;
SELECT @id;", cn, tx);
                AddBlockParams(cmd, hotelId, userId, userName, request, start, end);
                cmd.Parameters.Add("@id", SqlDbType.Int).Value = blockId.Value;
                savedBlockId = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
            }
            else
            {
                await using var cmd = new SqlCommand(@"
INSERT INTO dbo.RoomBlocksTB(HotelID,RoomID,RoomNo,BlockStartDate,BlockEndDate,Reason,username,userid,CreatedOn,IsActive)
OUTPUT INSERTED.BlockID
VALUES(@hotel,@roomId,@room,@start,@end,@reason,@username,@userid,@created,1);", cn, tx);
                AddBlockParams(cmd, hotelId, userId, userName, request, start, end);
                cmd.Parameters.Add("@roomId", SqlDbType.VarChar, 100).Value = legacyRoomId;
                cmd.Parameters.Add("@created", SqlDbType.DateTime).Value = _hotelClock.GetHotelNow(hotelId);
                savedBlockId = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
            }

            await InsertLogAsync(cn, tx, hotelId, userId, userName, ip, string.Empty,
                blockId.HasValue ? "UPDATE ROOM BLOCK" : "BLOCK ROOM",
                $"Room {request.RoomNo}, {start:yyyy-MM-dd} to {end:yyyy-MM-dd}, reason: {request.Reason}", ct);
            await tx.CommitAsync(ct);
            QueueAvailability(hotelId, hotelName, userId, userName, ip, start, end, request.CategoryId);
            return FrontDeskOperationResult.Ok(blockId.HasValue ? "Room block updated." : "Room blocked successfully.", new { blockId = savedBlockId });
        }
        catch (Exception ex)
        {
            try { await tx.RollbackAsync(ct); } catch { }
            _logger.Error(ex, "Room block operation failed for hotel {HotelId}, room {RoomNo}.", hotelId, request.RoomNo);
            await _dbLogger.LogExceptionAsync(ex, "Front Desk Calendar", blockId.HasValue ? "Update Room Block" : "Block Room", hotelId, userId, userName, ip, ct);
            return FrontDeskOperationResult.Fail("Unable to save room block. " + ex.Message);
        }
    }

    private async Task<string> ResolveRoomBlockRoomIdAsync(
        SqlConnection cn, SqlTransaction tx, string hotelId, string roomNo, CancellationToken ct)
    {
        // Different legacy databases used different physical room identifier names.
        // Discover the existing column first so we never reference a column that is absent.
        string columnName = string.Empty;
        await using (var find = new SqlCommand(@"
SELECT TOP (1) c.name
FROM sys.columns c
WHERE c.object_id=OBJECT_ID('dbo.RoomsTB')
  AND c.name IN ('RoomID','room_id','ID','id')
ORDER BY CASE c.name
           WHEN 'RoomID' THEN 0
           WHEN 'room_id' THEN 1
           WHEN 'ID' THEN 2
           ELSE 3
         END;", cn, tx))
        {
            columnName = Convert.ToString(await find.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture)?.Trim() ?? string.Empty;
        }

        if (!string.IsNullOrWhiteSpace(columnName))
        {
            // columnName comes only from the fixed whitelist above.
            await using var lookup = new SqlCommand($@"
SELECT TOP (1) CONVERT(varchar(100),[{columnName}])
FROM dbo.RoomsTB
WHERE Hotel_id=@hotel AND room_no=@room;", cn, tx);
            lookup.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            lookup.Parameters.Add("@room", SqlDbType.VarChar, 50).Value = roomNo.Trim();
            var value = Convert.ToString(await lookup.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture)?.Trim();
            if (!string.IsNullOrWhiteSpace(value)) return value;
        }

        // Older schemas store the room number itself in RoomBlocksTB.RoomID.
        return roomNo.Trim();
    }

    private static void AddBlockParams(SqlCommand cmd, string hotelId, string userId, string userName,
        FrontDeskRoomBlockRequest request, DateTime start, DateTime end)
    {
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@room", SqlDbType.VarChar, 50).Value = request.RoomNo.Trim();
        cmd.Parameters.Add("@start", SqlDbType.VarChar, 20).Value = LegacyDate(start);
        cmd.Parameters.Add("@end", SqlDbType.VarChar, 20).Value = LegacyDate(end);
        cmd.Parameters.Add("@reason", SqlDbType.VarChar, 500).Value = request.Reason.Trim();
        cmd.Parameters.Add("@username", SqlDbType.VarChar, 150).Value = userName ?? string.Empty;
        cmd.Parameters.Add("@userid", SqlDbType.VarChar, 100).Value = userId ?? string.Empty;
    }

    private async Task<string> FindBlockConflictAsync(SqlConnection cn, SqlTransaction tx, string hotelId, string roomNo,
        DateTime start, DateTime endInclusive, int? excludeBlockId, CancellationToken ct)
    {
        await using var cmd = new SqlCommand(@"
SELECT TOP (1) BlockID,
 COALESCE(TRY_CONVERT(date,BlockStartDate,110),TRY_CONVERT(date,BlockStartDate,23),TRY_CONVERT(date,BlockStartDate)) S,
 COALESCE(TRY_CONVERT(date,BlockEndDate,110),TRY_CONVERT(date,BlockEndDate,23),TRY_CONVERT(date,BlockEndDate)) E,
 ISNULL(Reason,'') Reason
FROM dbo.RoomBlocksTB WITH (UPDLOCK,HOLDLOCK)
WHERE HotelID=@hotel AND RoomNo=@room AND ISNULL(IsActive,0)=1
 AND (@exclude<=0 OR BlockID<>@exclude)
 AND COALESCE(TRY_CONVERT(date,BlockStartDate,110),TRY_CONVERT(date,BlockStartDate,23),TRY_CONVERT(date,BlockStartDate)) < DATEADD(day,1,@newEnd)
 AND @newStart < DATEADD(day,1,COALESCE(TRY_CONVERT(date,BlockEndDate,110),TRY_CONVERT(date,BlockEndDate,23),TRY_CONVERT(date,BlockEndDate)));", cn, tx);
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@room", SqlDbType.VarChar, 50).Value = roomNo;
        cmd.Parameters.Add("@exclude", SqlDbType.Int).Value = excludeBlockId ?? 0;
        cmd.Parameters.Add("@newStart", SqlDbType.Date).Value = start;
        cmd.Parameters.Add("@newEnd", SqlDbType.Date).Value = endInclusive;
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        if (!await rd.ReadAsync(ct)) return string.Empty;
        var blockStart = D(rd, "S");
        var blockEnd = D(rd, "E");
        return $"BlockID {I(rd, "BlockID")}, {blockStart?.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture) ?? "?"} - {blockEnd?.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture) ?? "?"}, {S(rd, "Reason")}";
    }

    private async Task<string> FindBookingConflictAsync(SqlConnection cn, SqlTransaction tx, string hotelId, string roomNo,
        DateTime arrival, DateTime departureExclusive, int excludePaymentId, CancellationToken ct)
    {
        await using var cmd = new SqlCommand(@"
SELECT TOP (1) ID,reg_id,
 COALESCE(TRY_CONVERT(date,ArrivalDate,110),TRY_CONVERT(date,ArrivalDate,23),TRY_CONVERT(date,ArrivalDate,103),TRY_CONVERT(date,ArrivalDate)) A,
 COALESCE(TRY_CONVERT(date,DepartureDate,110),TRY_CONVERT(date,DepartureDate,23),TRY_CONVERT(date,DepartureDate,103),TRY_CONVERT(date,DepartureDate)) D
FROM dbo.payments WITH (UPDLOCK,HOLDLOCK)
WHERE hotel_id=@hotel AND LTRIM(RTRIM(ISNULL(room_no,'')))=LTRIM(RTRIM(@room))
 AND LTRIM(RTRIM(ISNULL(descr,'')))='Room Rent'
 AND LOWER(LTRIM(RTRIM(ISNULL(res_status,'')))) IN ('reservation','check in','provisional','tentative')
 AND (@exclude<=0 OR ID<>@exclude)
 AND COALESCE(TRY_CONVERT(date,ArrivalDate,110),TRY_CONVERT(date,ArrivalDate,23),TRY_CONVERT(date,ArrivalDate,103),TRY_CONVERT(date,ArrivalDate)) < @departure
 AND @arrival < COALESCE(TRY_CONVERT(date,DepartureDate,110),TRY_CONVERT(date,DepartureDate,23),TRY_CONVERT(date,DepartureDate,103),TRY_CONVERT(date,DepartureDate))
ORDER BY ID;", cn, tx);
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@room", SqlDbType.VarChar, 50).Value = roomNo;
        cmd.Parameters.Add("@exclude", SqlDbType.Int).Value = excludePaymentId;
        cmd.Parameters.Add("@arrival", SqlDbType.Date).Value = arrival;
        cmd.Parameters.Add("@departure", SqlDbType.Date).Value = departureExclusive;
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        if (!await rd.ReadAsync(ct)) return string.Empty;
        return $"Reg {S(rd, "reg_id")}, {D(rd, "A"):dd/MM/yyyy} - {D(rd, "D"):dd/MM/yyyy}";
    }

    private async Task<bool> IsRoomFreeForReservationAsync(
        SqlConnection cn, SqlTransaction tx, string hotelId, string roomNo,
        DateTime arrival, DateTime departure, string excludeRegId, CancellationToken ct)
    {
        await using (var booking = new SqlCommand(@"
SELECT TOP (1) ID
FROM dbo.payments WITH (UPDLOCK,HOLDLOCK)
WHERE hotel_id=@hotel
  AND LTRIM(RTRIM(ISNULL(room_no,'')))=LTRIM(RTRIM(@room))
  AND LTRIM(RTRIM(ISNULL(descr,'')))='Room Rent'
  AND LOWER(LTRIM(RTRIM(ISNULL(res_status,'')))) IN ('reservation','check in','provisional','tentative')
  AND LTRIM(RTRIM(ISNULL(reg_id,'')))<>LTRIM(RTRIM(@excludeReg))
  AND COALESCE(TRY_CONVERT(date,ArrivalDate,110),TRY_CONVERT(date,ArrivalDate,23),TRY_CONVERT(date,ArrivalDate,103),TRY_CONVERT(date,ArrivalDate)) < @departure
  AND @arrival < COALESCE(TRY_CONVERT(date,DepartureDate,110),TRY_CONVERT(date,DepartureDate,23),TRY_CONVERT(date,DepartureDate,103),TRY_CONVERT(date,DepartureDate));", cn, tx))
        {
            booking.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            booking.Parameters.Add("@room", SqlDbType.VarChar, 50).Value = roomNo;
            booking.Parameters.Add("@excludeReg", SqlDbType.VarChar, 100).Value = NormalizeRegId(excludeRegId);
            booking.Parameters.Add("@arrival", SqlDbType.Date).Value = arrival.Date;
            booking.Parameters.Add("@departure", SqlDbType.Date).Value = departure.Date;
            if (await booking.ExecuteScalarAsync(ct) != null) return false;
        }

        var block = await FindBlockConflictAsync(cn, tx, hotelId, roomNo, arrival, departure.AddDays(-1), null, ct);
        if (block.Length > 0) return false;

        await using var room = new SqlCommand(@"
SELECT TOP (1) ISNULL(room_status,'')
FROM dbo.RoomsTB WITH (UPDLOCK,ROWLOCK)
WHERE Hotel_id=@hotel AND room_no=@room;", cn, tx);
        room.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        room.Parameters.Add("@room", SqlDbType.VarChar, 50).Value = roomNo;
        var status = Convert.ToString(await room.ExecuteScalarAsync(ct)) ?? string.Empty;
        return !status.Equals("Blocked", StringComparison.OrdinalIgnoreCase);
    }

    // Same-day historical stay does not occupy a night. An existing in-house guest
    // whose arrival was earlier is a conflict; another departure or an incoming
    // guest on this day is not. Never alter occupancy or billing in this check.
    private async Task<bool> CanPlaceCompletedSameDayCheckoutAsync(
        SqlConnection cn, SqlTransaction tx, string hotelId, string roomNo,
        DateTime checkoutDate, int excludePaymentId, CancellationToken ct)
    {
        await using (var cmd = new SqlCommand(@"
SELECT TOP (1) ID FROM dbo.payments WITH (UPDLOCK,HOLDLOCK)
WHERE hotel_id=@hotel AND LTRIM(RTRIM(ISNULL(room_no,'')))=@room
 AND ID<>@exclude AND LTRIM(RTRIM(ISNULL(descr,'')))='Room Rent'
 AND LOWER(LTRIM(RTRIM(ISNULL(res_status,'')))) IN ('check in','checked in','checkin')
 AND COALESCE(TRY_CONVERT(date,ArrivalDate,110),TRY_CONVERT(date,ArrivalDate,23),TRY_CONVERT(date,ArrivalDate,103),TRY_CONVERT(date,ArrivalDate))<@day
 AND COALESCE(TRY_CONVERT(date,DepartureDate,110),TRY_CONVERT(date,DepartureDate,23),TRY_CONVERT(date,DepartureDate,103),TRY_CONVERT(date,DepartureDate))>@day;", cn, tx))
        {
            cmd.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotelId;
            cmd.Parameters.Add("@room",SqlDbType.VarChar,50).Value=roomNo;
            cmd.Parameters.Add("@exclude",SqlDbType.Int).Value=excludePaymentId;
            cmd.Parameters.Add("@day",SqlDbType.Date).Value=checkoutDate;
            if(await cmd.ExecuteScalarAsync(ct)!=null) return false;
        }
        if ((await FindBlockConflictAsync(cn,tx,hotelId,roomNo,checkoutDate,checkoutDate,null,ct)).Length>0)
            return false;
        await using var room = new SqlCommand(@"
SELECT TOP (1) ISNULL(room_status,'') FROM dbo.RoomsTB WITH (UPDLOCK,HOLDLOCK)
WHERE Hotel_id=@hotel AND room_no=@room;",cn,tx);
        room.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotelId;
        room.Parameters.Add("@room",SqlDbType.VarChar,50).Value=roomNo;
        var status=Convert.ToString(await room.ExecuteScalarAsync(ct))??string.Empty;
        return !status.Equals("Blocked",StringComparison.OrdinalIgnoreCase);
    }

    private async Task<bool> IsRoomFreeAsync(SqlConnection cn, SqlTransaction tx, string hotelId, string roomNo,
        DateTime arrival, DateTime departure, int excludePaymentId, CancellationToken ct)
    {
        var booking = await FindBookingConflictAsync(cn, tx, hotelId, roomNo, arrival, departure, excludePaymentId, ct);
        if (booking.Length > 0) return false;
        var block = await FindBlockConflictAsync(cn, tx, hotelId, roomNo, arrival, departure.AddDays(-1), null, ct);
        if (block.Length > 0) return false;
        await using var cmd = new SqlCommand(@"
SELECT TOP (1) ISNULL(room_status,'') FROM dbo.RoomsTB WITH (UPDLOCK,HOLDLOCK)
WHERE Hotel_id=@hotel AND room_no=@room;", cn, tx);
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@room", SqlDbType.VarChar, 50).Value = roomNo;
        var status = Convert.ToString(await cmd.ExecuteScalarAsync(ct)) ?? string.Empty;
        return !status.Equals("Blocked", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<BookingRow?> GetBookingRowForUpdateAsync(SqlConnection cn, SqlTransaction? tx, string hotelId, string regId, int paymentId, CancellationToken ct)
    {
        // READPAST is safe for read-only loading, but not when the move/resize transaction
        // locks the selected payment row.  Using READPAST together with HOLDLOCK/UPDLOCK can
        // trigger SQL Server 4132 on databases that use READ_COMMITTED_SNAPSHOT.
        var paymentHint = tx == null ? "READPAST" : "UPDLOCK,ROWLOCK";
        var categoryHint = tx == null ? "WITH (READPAST)" : string.Empty;
        await using var cmd = new SqlCommand($@"
SELECT TOP (1) p.ID,p.reg_id,ISNULL(p.room_no,'') room_no,ISNULL(p.[Type],'') room_category,
 ISNULL(CONVERT(varchar(100),p.category_id),ISNULL(CONVERT(varchar(100),cr.localcategoryid),'')) category_id,
 COALESCE(TRY_CONVERT(date,p.ArrivalDate,110),TRY_CONVERT(date,p.ArrivalDate,23),TRY_CONVERT(date,p.ArrivalDate,103),TRY_CONVERT(date,p.ArrivalDate)) A,
 COALESCE(TRY_CONVERT(date,p.DepartureDate,110),TRY_CONVERT(date,p.DepartureDate,23),TRY_CONVERT(date,p.DepartureDate,103),TRY_CONVERT(date,p.DepartureDate)) D,
 p.actual_checkout_date AS actual_checkout_date,
 ISNULL(p.res_status,'') res_status,
 ISNULL(TRY_CONVERT(decimal(18,2),p.rate),0) rate,
 ISNULL(TRY_CONVERT(decimal(18,2),p.GST),0) gst,
 ISNULL(TRY_CONVERT(decimal(18,2),p.Bed),0) bed,
 ISNULL(TRY_CONVERT(decimal(18,2),p.discount),0) discount,
 ISNULL(TRY_CONVERT(decimal(18,2),p.totalamount),0) total
FROM dbo.payments p WITH ({paymentHint})
LEFT JOIN dbo.create_room cr {categoryHint} ON cr.hotel_id=p.hotel_id AND cr.description=p.[Type]
WHERE p.hotel_id=@hotel AND p.reg_id=@reg AND p.ID=@id AND LTRIM(RTRIM(ISNULL(p.descr,'')))='Room Rent';", cn, tx);
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@reg", SqlDbType.VarChar, 100).Value = NormalizeRegId(regId);
        cmd.Parameters.Add("@id", SqlDbType.Int).Value = paymentId;
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        if (!await rd.ReadAsync(ct)) return null;
        var a = D(rd, "A"); var d = D(rd, "D");
        if (!a.HasValue || !d.HasValue) return null;
        return new BookingRow
        {
            PaymentId = I(rd, "ID"), RegId = S(rd, "reg_id"), RoomNo = S(rd, "room_no"),
            CategoryName = S(rd, "room_category"), CategoryId = S(rd, "category_id"),
            Arrival = a.Value, Departure = d.Value, ActualCheckoutDate = D(rd, "actual_checkout_date"), Status = S(rd, "res_status"),
            Rate = M(rd, "rate"), Gst = M(rd, "gst"), Bed = M(rd, "bed"), Discount = M(rd, "discount"), Total = M(rd, "total")
        };
    }

    private async Task<(string CategoryId, string CategoryName)?> GetRoomInfoAsync(SqlConnection cn, SqlTransaction tx, string hotelId, string roomNo, CancellationToken ct)
    {
        await using var cmd = new SqlCommand(@"
SELECT TOP (1) ISNULL(CONVERT(varchar(100),cr.localcategoryid),'') category_id,ISNULL(r.room_category,'') category_name
FROM dbo.RoomsTB r WITH (UPDLOCK,ROWLOCK)
LEFT JOIN dbo.create_room cr ON cr.hotel_id=r.Hotel_id AND cr.description=r.room_category
WHERE r.Hotel_id=@hotel AND r.room_no=@room;", cn, tx);
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@room", SqlDbType.VarChar, 50).Value = roomNo;
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        if (!await rd.ReadAsync(ct)) return null;
        return (S(rd, "category_id"), S(rd, "category_name"));
    }

    private async Task<decimal> GetCategoryRateAsync(SqlConnection cn, SqlTransaction tx, string hotelId, string categoryId, string categoryName, DateTime date, CancellationToken ct)
    {
        await using var cmd = new SqlCommand(@"
SELECT TOP (1)
 COALESCE(TRY_CONVERT(decimal(18,2),dr.rate),TRY_CONVERT(decimal(18,2),cp.rate),TRY_CONVERT(decimal(18,2),cr.rate),0)
FROM dbo.create_room cr
LEFT JOIN dbo.category_plan cp ON cp.hotel_id=cr.hotel_id AND cp.category_id=cr.localcategoryid
LEFT JOIN dbo.datesrates dr ON dr.hotel_id=cr.hotel_id AND dr.category_id=cr.localcategoryid
  AND dr.planid=cp.plan_id AND COALESCE(TRY_CONVERT(date,dr.date,110),TRY_CONVERT(date,dr.date,23),TRY_CONVERT(date,dr.date))=@date
WHERE cr.hotel_id=@hotel AND LTRIM(RTRIM(ISNULL(cr.category,'')))='Room Rent'
 AND ((@cid<>'' AND CONVERT(varchar(100),cr.localcategoryid)=@cid) OR cr.description=@name)
ORDER BY CASE WHEN dr.rate IS NOT NULL THEN 0 WHEN cp.rate IS NOT NULL THEN 1 ELSE 2 END;", cn, tx);
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@cid", SqlDbType.VarChar, 100).Value = categoryId ?? string.Empty;
        cmd.Parameters.Add("@name", SqlDbType.VarChar, 150).Value = categoryName ?? string.Empty;
        cmd.Parameters.Add("@date", SqlDbType.Date).Value = date.Date;
        try
        {
            var value = await cmd.ExecuteScalarAsync(ct);
            return value == null || value == DBNull.Value ? 0m : Convert.ToDecimal(value, CultureInfo.InvariantCulture);
        }
        catch (SqlException)
        {
            // Some legacy databases do not have every optional rate column/table shape.
            await using var fallback = new SqlCommand(@"
SELECT TOP (1) ISNULL(TRY_CONVERT(decimal(18,2),rate),0)
FROM dbo.create_room WHERE hotel_id=@hotel AND ((@cid<>'' AND CONVERT(varchar(100),localcategoryid)=@cid) OR description=@name);", cn, tx);
            fallback.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            fallback.Parameters.Add("@cid", SqlDbType.VarChar, 100).Value = categoryId ?? string.Empty;
            fallback.Parameters.Add("@name", SqlDbType.VarChar, 150).Value = categoryName ?? string.Empty;
            var value = await fallback.ExecuteScalarAsync(ct);
            return value == null || value == DBNull.Value ? 0m : Convert.ToDecimal(value, CultureInfo.InvariantCulture);
        }
    }

    private async Task<decimal> GetHistoricalTaxPerNightAsync(
        SqlConnection cn, SqlTransaction tx, string hotelId, string regId,
        string roomNo, string roomType, string planId, string taxColumn, CancellationToken ct)
    {
        // taxColumn is controlled by this service; never pass arbitrary user input here.
        taxColumn = taxColumn.Equals("Bed", StringComparison.OrdinalIgnoreCase) ? "Bed" : "GST";
        await using var cmd = new SqlCommand($@"
SELECT TOP (1)
    TRY_CONVERT(decimal(18,4),ISNULL({taxColumn},0)) /
    NULLIF(TRY_CONVERT(decimal(18,4),NULLIF(Nights,'')),0)
FROM dbo.payments
WHERE hotel_id=@hotel
  AND reg_id=@reg
  AND LTRIM(RTRIM(ISNULL(descr,'')))='Room Rent'
  AND LTRIM(RTRIM(ISNULL(room_no,'')))=@room
  AND LTRIM(RTRIM(ISNULL([Type],'')))=@type
  AND LTRIM(RTRIM(ISNULL(rateplan,'')))=@plan
  AND TRY_CONVERT(decimal(18,4),ISNULL({taxColumn},0))>0
  AND TRY_CONVERT(decimal(18,4),NULLIF(Nights,''))>0
ORDER BY
    COALESCE(
        TRY_CONVERT(date,ArrivalDate,110),
        TRY_CONVERT(date,ArrivalDate,23),
        TRY_CONVERT(date,ArrivalDate,101),
        TRY_CONVERT(date,ArrivalDate,103),
        TRY_CONVERT(date,ArrivalDate)
    ) ASC,
    ID ASC;", cn, tx);
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@reg", SqlDbType.VarChar, 100).Value = NormalizeRegId(regId);
        cmd.Parameters.Add("@room", SqlDbType.VarChar, 50).Value = roomNo ?? string.Empty;
        cmd.Parameters.Add("@type", SqlDbType.VarChar, 150).Value = roomType ?? string.Empty;
        cmd.Parameters.Add("@plan", SqlDbType.VarChar, 100).Value = planId ?? string.Empty;
        var raw = await cmd.ExecuteScalarAsync(ct);
        if (raw == null || raw == DBNull.Value) return 0m;
        return decimal.TryParse(Convert.ToString(raw, CultureInfo.InvariantCulture),
            NumberStyles.Any, CultureInfo.InvariantCulture, out var value)
            ? Math.Round(value, 4, MidpointRounding.AwayFromZero)
            : 0m;
    }

    private async Task SyncMasterDatesFromPaymentsAsync(
        SqlConnection cn, SqlTransaction tx, string hotelId, string regId, CancellationToken ct)
    {
        await using var cmd = new SqlCommand(@"
;WITH x AS
(
    SELECT
        MIN(COALESCE(TRY_CONVERT(date,ArrivalDate,110),TRY_CONVERT(date,ArrivalDate,23),TRY_CONVERT(date,ArrivalDate,103),TRY_CONVERT(date,ArrivalDate))) MinArr,
        MAX(COALESCE(TRY_CONVERT(date,DepartureDate,110),TRY_CONVERT(date,DepartureDate,23),TRY_CONVERT(date,DepartureDate,103),TRY_CONVERT(date,DepartureDate))) MaxDep
    FROM dbo.payments
    WHERE hotel_id=@hotel AND reg_id=@reg AND LTRIM(RTRIM(ISNULL(descr,'')))='Room Rent'
      AND LOWER(LTRIM(RTRIM(ISNULL(res_status,'')))) IN ('reservation','check in','provisional','tentative')
)
UPDATE g
SET ArrivalDate=CONVERT(varchar(10),x.MinArr,110),
    DepartureDate=CONVERT(varchar(10),x.MaxDep,110),
    totalnights=CONVERT(varchar(20),DATEDIFF(day,x.MinArr,x.MaxDep))
FROM dbo.GuestInformationLogTB g CROSS JOIN x
WHERE g.hotel_id=@hotel AND g.reg_id=@reg AND x.MinArr IS NOT NULL AND x.MaxDep IS NOT NULL;

;WITH x AS
(
    SELECT
        MIN(COALESCE(TRY_CONVERT(date,ArrivalDate,110),TRY_CONVERT(date,ArrivalDate,23),TRY_CONVERT(date,ArrivalDate,103),TRY_CONVERT(date,ArrivalDate))) MinArr,
        MAX(COALESCE(TRY_CONVERT(date,DepartureDate,110),TRY_CONVERT(date,DepartureDate,23),TRY_CONVERT(date,DepartureDate,103),TRY_CONVERT(date,DepartureDate))) MaxDep
    FROM dbo.payments
    WHERE hotel_id=@hotel AND reg_id=@reg AND LTRIM(RTRIM(ISNULL(descr,'')))='Room Rent'
      AND LOWER(LTRIM(RTRIM(ISNULL(res_status,'')))) IN ('reservation','check in','provisional','tentative')
)
UPDATE n
SET ArrivalDate=CONVERT(varchar(10),x.MinArr,110),
    dept_date=CONVERT(varchar(10),x.MaxDep,110),
    totalnights=CONVERT(varchar(20),DATEDIFF(day,x.MinArr,x.MaxDep))
FROM dbo.NewReservationsTB n CROSS JOIN x
WHERE n.hotel_id=@hotel AND n.reg_id=@reg AND x.MinArr IS NOT NULL AND x.MaxDep IS NOT NULL;", cn, tx);
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@reg", SqlDbType.VarChar, 100).Value = NormalizeRegId(regId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // A new date segment inherits guest counts for its physical room, not a blank
    // default. Prior segments with counts win over a zero-valued parent row.
    private static async Task<(int Adults, int Children, int Infants)> ReadExtensionOccupancyAsync(
        SqlConnection cn, SqlTransaction tx, string hotelId, string regId,
        string roomNo, int parentId, CancellationToken ct)
    {
        await using var cmd = new SqlCommand(@"
SELECT TOP (1)
    ISNULL(TRY_CONVERT(int,room_adults),0) AS adults,
    ISNULL(TRY_CONVERT(int,room_children),0) AS children,
    ISNULL(TRY_CONVERT(int,room_infants),0) AS infants
FROM dbo.payments WITH (UPDLOCK)
WHERE hotel_id=@hotel AND reg_id=@reg AND LTRIM(RTRIM(ISNULL(room_no,'')))=@room
  AND LTRIM(RTRIM(ISNULL(descr,'')))='Room Rent'
  AND (ISNULL(TRY_CONVERT(int,room_adults),0)+ISNULL(TRY_CONVERT(int,room_children),0)+ISNULL(TRY_CONVERT(int,room_infants),0))>0
ORDER BY ID DESC;", cn, tx);
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@reg", SqlDbType.VarChar, 100).Value = regId;
        cmd.Parameters.Add("@room", SqlDbType.VarChar, 50).Value = roomNo;
        cmd.Parameters.Add("@parent", SqlDbType.Int).Value = parentId;
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        if (await rd.ReadAsync(ct))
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

    private async Task RefreshPaymentSummaryAsync(
        SqlConnection cn, SqlTransaction tx, string hotelId, string regId, CancellationToken ct)
    {
        await using var cmd = new SqlCommand(@"
DECLARE @grand decimal(18,2) = ISNULL((
    SELECT SUM(ISNULL(TRY_CONVERT(decimal(18,2),totalamount),0))
    FROM dbo.payments WHERE hotel_id=@hotel AND reg_id=@reg
),0);
DECLARE @paid decimal(18,2) = ISNULL((
    SELECT SUM(ISNULL(TRY_CONVERT(decimal(18,2),paid_amount),0))
    FROM dbo.PaymentsLogTB WHERE hotel_id=@hotel AND reg_id=@reg
),0);
UPDATE dbo.PaymentsUpdateTB
SET grand_total=@grand,
    payable=@grand,
    paid_amount=@paid,
    remaining_amount=@grand-@paid
WHERE hotel_id=@hotel AND reg_id=@reg;", cn, tx);
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@reg", SqlDbType.VarChar, 100).Value = NormalizeRegId(regId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task InsertRoomChangeLogAsync(SqlConnection cn, SqlTransaction tx, string hotelId, string regId,
        string oldCatId, string newCatId, string oldCat, string newCat, string oldRoom, string newRoom,
        string userId, string userName, string ip, string remarks, CancellationToken ct)
    {
        try
        {
            var now = _hotelClock.GetHotelNow(hotelId);
            var actionType =
                !string.Equals(oldRoom ?? string.Empty, newRoom ?? string.Empty, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(oldCat ?? string.Empty, newCat ?? string.Empty, StringComparison.OrdinalIgnoreCase)
                    ? "CHANGE"
                    : "CHANGE";

            // Match the legacy WebForms RoomChangeLogTB column names exactly.
            await using var cmd = new SqlCommand(@"
IF OBJECT_ID('dbo.RoomChangeLogTB','U') IS NOT NULL
BEGIN
    INSERT INTO dbo.RoomChangeLogTB
    (
        ActionType, LogDate, LogTime,
        HotelID, RegID,
        OldCategoryId, NewCategoryId,
        OldCategoryName, NewCategoryName,
        OldRoomNo, NewRoomNo,
        UserId, username, SystemName, IPAddress,
        Remarks
    )
    VALUES
    (
        @ActionType, @LogDate, @LogTime,
        @HotelID, @RegID,
        @OldCategoryId, @NewCategoryId,
        @OldCategoryName, @NewCategoryName,
        @OldRoomNo, @NewRoomNo,
        @UserId, @UserName, @SystemName, @IPAddress,
        @Remarks
    );
END;", cn, tx);

            cmd.Parameters.Add("@ActionType", SqlDbType.VarChar, 50).Value = actionType;
            cmd.Parameters.Add("@LogDate", SqlDbType.VarChar, 20).Value = now.ToString("MM-dd-yyyy", CultureInfo.InvariantCulture);
            cmd.Parameters.Add("@LogTime", SqlDbType.Time).Value = now.TimeOfDay;
            cmd.Parameters.Add("@HotelID", SqlDbType.VarChar, 100).Value = hotelId ?? string.Empty;
            cmd.Parameters.Add("@RegID", SqlDbType.VarChar, 100).Value = NormalizeRegId(regId);
            cmd.Parameters.Add("@OldCategoryId", SqlDbType.VarChar, 100).Value = oldCatId ?? string.Empty;
            cmd.Parameters.Add("@NewCategoryId", SqlDbType.VarChar, 100).Value = newCatId ?? string.Empty;
            cmd.Parameters.Add("@OldCategoryName", SqlDbType.VarChar, 150).Value = oldCat ?? string.Empty;
            cmd.Parameters.Add("@NewCategoryName", SqlDbType.VarChar, 150).Value = newCat ?? string.Empty;
            cmd.Parameters.Add("@OldRoomNo", SqlDbType.VarChar, 50).Value = oldRoom ?? string.Empty;
            cmd.Parameters.Add("@NewRoomNo", SqlDbType.VarChar, 50).Value = newRoom ?? string.Empty;
            cmd.Parameters.Add("@UserId", SqlDbType.VarChar, 100).Value = userId ?? string.Empty;
            cmd.Parameters.Add("@UserName", SqlDbType.VarChar, 150).Value = userName ?? string.Empty;
            cmd.Parameters.Add("@SystemName", SqlDbType.VarChar, 150).Value = Environment.MachineName ?? string.Empty;
            cmd.Parameters.Add("@IPAddress", SqlDbType.VarChar, 100).Value = ip ?? string.Empty;
            cmd.Parameters.Add("@Remarks", SqlDbType.VarChar, -1).Value = remarks ?? string.Empty;
            await cmd.ExecuteNonQueryAsync(ct);
        }
        catch (SqlException ex)
        {
            _logger.Debug(ex, "RoomChangeLogTB insert skipped due to legacy schema mismatch.");
        }
    }


    private async Task InsertLogAsync(SqlConnection cn, SqlTransaction? tx, string hotelId, string userId, string userName, string ip,
        string regId, string action, string detail, CancellationToken ct)
    {
        // Only use existing legacy audit tables. Reservation-specific entries
        // are written to dbo.Reserv_log below; a dedicated action-log table
        // is not part of the deployed database schema.
        // Match the existing WebForms Log_helper behavior:
        // ActionLogTB for every calendar action + Reserv_log for reservation-specific actions.
        await _dbLogger.LogActionTransactionalAsync(
            cn, tx,
            "FDO Calander",
            action ?? string.Empty,
            hotelId,
            userId,
            detail ?? string.Empty,
            ip,
            ct);

        if (!string.IsNullOrWhiteSpace(regId))
        {
            var changes = await ReservationChangeAudit.ChangesSinceCaptureAsync(
                cn, tx, hotelId, NormalizeRegId(regId), ct, action);
            await _dbLogger.InsertReservationLogTransactionalAsync(
                cn, tx,
                NormalizeRegId(regId),
                (detail ?? string.Empty) + changes,
                userId,
                userName,
                hotelId,
                action ?? string.Empty,
                ip,
                ct);
        }
    }


    private void QueueAvailability(string hotelId, string hotelName, string userId, string userName, string ip,
        DateTime start, DateTime end, string categoryId)
    {
        if (string.IsNullOrWhiteSpace(categoryId)) return;
        if (end < start) (start, end) = (end, start);
        _availabilityQueue.Queue(new AvailabilityAutoUpdateJob(
            hotelId, hotelName, userId, userName, ip, start.Date, end.Date, categoryId.Trim()));
    }

    // This sensitive historical correction is property-scoped even for legacy
    // hotel/main accounts. Hotel staff also require their own two action grants.
    // Do not change the shared legacy permission policy for unrelated actions.
    private async Task<bool> CanDragAfterCheckOutAsync(string hotelId, string userId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(hotelId) || hotelId.Length > 100 ||
            string.IsNullOrWhiteSpace(userId) || userId.Length > 100) return false;
        const string sql = @"
DECLARE @accountHotel varchar(100), @accountRole varchar(100);
SELECT TOP (1) @accountHotel=CONVERT(varchar(100),hotel_id),
    @accountRole=LOWER(LTRIM(RTRIM(ISNULL(role,''))))
FROM dbo.Hms_accounts
WHERE CONVERT(varchar(100),user_id)=@user
  AND CONVERT(varchar(100),hotel_id) IN (@hotel,'-1')
ORDER BY CASE WHEN CONVERT(varchar(100),hotel_id)='-1' THEN 0 ELSE 1 END;

-- Missing action, missing grant, inactive grant or explicit denial all deny.
-- Both actions must be allocated to the current hotel; a user grant cannot
-- override a missing/denied hotel grant. Use the same Calendar menu as ActionScope.
;WITH Grants AS (
    SELECT LOWER(LTRIM(RTRIM(pa.action_name))) AS action_name,
        CASE WHEN ISNULL(h.is_allowed,0)=1 AND @accountHotel IS NOT NULL
           AND (@accountHotel='-1' OR @accountRole='hotel' OR ISNULL(u.is_allowed,0)=1)
        THEN 1 ELSE 0 END AS allowed
    FROM dbo.PageActionsTB pa
    OUTER APPLY (
        SELECT TOP (1) g.is_allowed
        FROM dbo.UserActionPermissionsTB g
        WHERE g.menuid=pa.menuid AND g.action_id=pa.action_id
          AND CONVERT(varchar(100),g.hotel_id)=@hotel
          AND LOWER(LTRIM(RTRIM(ISNULL(g.permission_for,''))))='hotel'
          AND ISNULL(g.is_active,0)=1
        ORDER BY ISNULL(g.updated_date,g.created_date) DESC,g.permission_id DESC
    ) h
    OUTER APPLY (
        SELECT TOP (1) g.is_allowed
        FROM dbo.UserActionPermissionsTB g
        WHERE g.menuid=pa.menuid AND g.action_id=pa.action_id
          AND CONVERT(varchar(100),g.hotel_id)=@hotel
          AND CONVERT(varchar(100),g.user_id)=@user
          AND LOWER(LTRIM(RTRIM(ISNULL(g.permission_for,''))))<>'hotel'
          AND ISNULL(g.is_active,0)=1
        ORDER BY ISNULL(g.updated_date,g.created_date) DESC,g.permission_id DESC
    ) u
    WHERE pa.menuid=721 AND ISNULL(pa.is_active,0)=1
      AND LOWER(LTRIM(RTRIM(pa.action_name))) IN ('reservationdragdrop','dragaftercheckout')
), Effective AS (
    SELECT action_name, MIN(allowed) AS allowed FROM Grants GROUP BY action_name
)
SELECT CASE WHEN COUNT(*)=2 AND MIN(allowed)=1 THEN 1 ELSE 0 END FROM Effective;";
        try
        {
            await using var cn = new SqlConnection(_connectionString);
            await cn.OpenAsync(ct);
            await using var cmd = new SqlCommand(sql, cn) { CommandTimeout = 10 };
            cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 100).Value = hotelId;
            cmd.Parameters.Add("@user", SqlDbType.VarChar, 100).Value = userId;
            return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) == 1;
        }
        catch (SqlException ex)
        {
            _logger.Debug(ex, "Drag After Check-Out permission lookup failed; access denied.");
            return false;
        }
    }

    private async Task<FrontDeskCalendarPermissions> GetPermissionsAsync(string hotelId, string userId, string role, CancellationToken ct, bool legacyOnly = false)
    {
        var scope = legacyOnly ? null : await FrontDeskCalendarActionScope.LoadAsync(_connectionString, hotelId, userId, ct);
        if (scope != null && !scope.IsLegacyAccount)
        {
            bool Has(string action) => scope.Allows(action);
            return new FrontDeskCalendarPermissions
            {
                StaffOnly = true, Actions = scope.Actions,
                CanViewDetails = Has("ReservationViewDetails"),
                CanDragDrop = Has("ReservationDragDrop"),
                CanExtendShrink = Has("ReservationExtendShrink"),
                CanBlockRoom = Has("BlockRoom"),
                CanMarkRoomClean = Has("RoomClean"),
                CanChangeRoom = Has("ReservationDragDrop"),
                CanOnlineCardPayment = Has("vcPayment"),
                CanPdqPayment = Has("pdqPayment"),
                CanManualPayment = Has("ManualPayment"),
                CanRefund = Has("Refund"),
                CanAddPastPayment = Has("AddPastPayment"),
                CanAdjustPayment = Has("AdjustPayment"),
                CanDeleteReservation = Has("DeleteRoom"),
                CanDeleteAfterCheckIn = Has("DeleteAfterCheckIn"),
                CanDeleteAfterCheckOut = Has("DeleteAfterCheckOut")
            };
        }
        // Original hotel/main-account rules, including legacy financial permissions.
        var permissions = new FrontDeskCalendarPermissions { StaffOnly = false, CanManualPayment = true };
        var hasLegacyManagerRole = role.Equals("hotel", StringComparison.OrdinalIgnoreCase)
            || role.Equals("manager", StringComparison.OrdinalIgnoreCase);
        if (hasLegacyManagerRole)
        {
            permissions.CanDeleteReservation = true;
            permissions.CanDeleteAfterCheckIn = true;
            permissions.CanDeleteAfterCheckOut = true;
            // Legacy role permissions continue below; financial actions are explicit only.
        }

        if (!hasLegacyManagerRole) try
        {
            await using var cn = new SqlConnection(_connectionString);
            await cn.OpenAsync(ct);
            await using var cmd = new SqlCommand(@"
DECLARE @menuid int=(SELECT TOP (1) menuid FROM dbo.AddMenuTB WITH (READPAST)
 WHERE REPLACE(REPLACE(LOWER(ISNULL(pagename,'')),'.aspx',''),' ','') IN ('frontdeskcalender','frontdeskcalendar','calendar')
 ORDER BY menuid);
SELECT pa.action_name,
       CASE WHEN NOT EXISTS(SELECT 1 FROM dbo.UserActionPermissionsTB x WITH (READPAST) WHERE x.menuid=@menuid AND x.action_id=pa.action_id AND ISNULL(x.is_active,0)=1)
            THEN 1
            ELSE ISNULL(MAX(CASE WHEN ISNULL(u.is_allowed,0)=1 THEN 1 ELSE 0 END),0) END AS allowed
FROM dbo.PageActionsTB pa WITH (READPAST)
LEFT JOIN dbo.UserActionPermissionsTB u WITH (READPAST)
  ON u.menuid=pa.menuid AND u.action_id=pa.action_id AND ISNULL(u.is_active,0)=1
 AND (CONVERT(varchar(100),u.user_id)=@user OR (CONVERT(varchar(100),u.hotel_id)=@hotel AND LOWER(LTRIM(RTRIM(ISNULL(u.permission_for,''))))='hotel'))
WHERE pa.menuid=@menuid AND ISNULL(pa.is_active,1)=1
GROUP BY pa.action_id,pa.action_name;", cn);
            cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            cmd.Parameters.Add("@user", SqlDbType.VarChar, 100).Value = userId;
            var map = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            while (await rd.ReadAsync(ct)) map[S(rd, "action_name")] = I(rd, "allowed") == 1;
            bool Has(string name, bool fallback = true) => !map.TryGetValue(name, out var value) ? fallback : value;
            bool HasAny(bool fallback, params string[] aliases)
            {
                var configured = aliases.Where(x => map.ContainsKey(x)).ToArray();
                return configured.Length == 0 ? fallback : configured.Any(x => map[x]);
            }
            permissions.CanViewDetails = Has("ReservationViewDetails");
            permissions.CanDragDrop = Has("ReservationDragDrop");
            permissions.CanExtendShrink = Has("ReservationExtendShrink");
            permissions.CanBlockRoom = Has("BlockRoom");
            permissions.CanMarkRoomClean = Has("AllowDirty") || Has("RoomClean");
            permissions.CanChangeRoom = Has("ChangeRoom") || Has("ChangeReservationRoom");
            // Match the legacy action aliases used by the WebForms calendar.
            permissions.CanOnlineCardPayment = HasAny(true, "vcPayment", "ChargeVC", "VirtualCard", "VC_PAYMENT", "CardPayment", "card_payment");
            permissions.CanPdqPayment = HasAny(true, "pdqPayment", "PDQ_PAYMENT", "PDQPayment", "pdq_payment");
            // Refund is deliberately resolved by the strict shared financial policy below.
            permissions.CanDeleteReservation = Has("DeleteReservation", false);
            permissions.CanDeleteAfterCheckIn = Has("DeleteAfterCheckIn", false);
            permissions.CanDeleteAfterCheckOut = Has("DeleteAfterCheckOut", false);
        }
        catch (Exception ex)
        {
            // Preserve calendar usability if permissions were not configured in an older property database.
            _logger.Debug(ex, "Calendar permissions could not be loaded; non-destructive actions stay enabled.");
        }

        // Sensitive payments have explicit, server-enforced hotel/user permissions.
        // Never infer them from role or legacy default-allow action resolution.
        try
        {
            await using var permissionConnection = new SqlConnection(_connectionString);
            await permissionConnection.OpenAsync(ct);
            var financial = await CalendarFinancialPermissions.LoadAsync(permissionConnection, hotelId, userId, ct);
            permissions.CanRefund = financial.CanRefund;
            permissions.CanAddPastPayment = financial.CanAddPastPayment;
            permissions.CanAdjustPayment = financial.CanAdjustPayment;
        }
        catch (Exception ex)
        {
            permissions.CanRefund = false;
            permissions.CanAddPastPayment = false;
            permissions.CanAdjustPayment = false;
            _logger.Debug(ex, "Financial action permission check failed; actions denied.");
        }
        return permissions;
    }

    private sealed class PaymentCapabilities
    {
        public bool StripeConfigured { get; set; }
        public bool CloverConfigured { get; set; }
    }

    private async Task<PaymentCapabilities> GetPaymentCapabilitiesAsync(string hotelId, CancellationToken ct)
    {
        var cacheKey = $"fdc:payment-capabilities:{hotelId}";
        if (_cache.TryGetValue(cacheKey, out PaymentCapabilities? cached) && cached != null)
            return cached;

        var result = new PaymentCapabilities();
        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);

        // Use the same property configuration checks already used by Check-In.
        // Older property databases may not have one of these tables, so each
        // provider is isolated and simply remains unavailable when not configured.
        try
        {
            await using var stripe = new SqlCommand(
                "SELECT COUNT(*) FROM dbo.HotelStripeAccounts WITH (READPAST) WHERE HotelId=@hotel AND ISNULL(AccessToken,'')<>'';", cn);
            stripe.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            result.StripeConfigured = Convert.ToInt32(await stripe.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) > 0;
        }
        catch (SqlException ex)
        {
            _logger.Debug(ex, "Stripe availability could not be resolved for Front Desk Calendar.");
        }

        try
        {
            await using var clover = new SqlCommand(
                "SELECT COUNT(*) FROM dbo.clovertb WITH (READPAST) WHERE hotel_id=@hotel AND ISNULL(access_token,'')<>'';", cn);
            clover.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            result.CloverConfigured = Convert.ToInt32(await clover.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) > 0;
        }
        catch (SqlException ex)
        {
            _logger.Debug(ex, "PDQ/Clover availability could not be resolved for Front Desk Calendar.");
        }

        _cache.Set(cacheKey, result, TimeSpan.FromMinutes(2));
        return result;
    }

    private async Task<string> GetCurrencySymbolAsync(string hotelId, CancellationToken ct)
    {
        var key = $"fdc:currency:{hotelId}";
        if (_cache.TryGetValue(key, out string? cached) && !string.IsNullOrWhiteSpace(cached)) return cached;
        try
        {
            await using var cn = new SqlConnection(_connectionString);
            await cn.OpenAsync(ct);
            await using var cmd = new SqlCommand("SELECT TOP (1) ISNULL(NULLIF(currency_sign,''),'£') FROM dbo.HotelsSignUpTB WITH (READPAST) WHERE hotel_id=@hotel;", cn);
            cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            var symbol = Convert.ToString(await cmd.ExecuteScalarAsync(ct))?.Trim();
            if (string.IsNullOrWhiteSpace(symbol)) symbol = "£";
            _cache.Set(key, symbol, TimeSpan.FromMinutes(10));
            return symbol;
        }
        catch { return "£"; }
    }

    private static DateTime? ParseLegacyDateValue(object? value)
    {
        if (value == null || value == DBNull.Value) return null;
        if (value is DateTime dt) return dt.Date;
        var text = Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim();
        if (string.IsNullOrWhiteSpace(text)) return null;
        return TryParseLegacyDate(text, out var parsed) ? parsed.Date : null;
    }

    private static string B64UrlEncode(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value ?? string.Empty);
        return Convert.ToBase64String(bytes).Replace('+','-').Replace('/','_').TrimEnd('=');
    }

    private static string NormalizeCurrencyCode(string? value)
    {
        var v = (value ?? string.Empty).Trim().ToUpperInvariant();
        return v switch
        {
            "£" or "GBP" => "GBP",
            "$" or "USD" => "USD",
            "€" or "EUR" => "EUR",
            "PKR" or "RS" or "RS." or "₨" => "PKR",
            _ when v.Length == 3 => v,
            _ => "GBP"
        };
    }

    private static string DecryptEmailPassword(string encrypted)
    {
        if (string.IsNullOrWhiteSpace(encrypted)) return string.Empty;
        var entropy = Encoding.UTF8.GetBytes("ORA_PMS_EMAIL_SETTINGS_V1");
        var bytes = Convert.FromBase64String(encrypted);
        return Encoding.UTF8.GetString(
            ProtectedData.Unprotect(bytes, entropy, DataProtectionScope.LocalMachine));
    }

    private static string LegacyStatusCode(string status)
    {
        var s = (status ?? string.Empty).Trim().ToLowerInvariant();
        if (s is "check out" or "checked out" or "checkout") return "CO";
        if (s is "check in" or "checked in" or "checkin") return "O";
        if (s is "provisional" or "tentative") return "P";
        return "R";
    }

    private static string LegacyPaymentStatus(decimal grandTotal, decimal paidAmount, decimal remainingAmount)
    {
        grandTotal = Math.Round(grandTotal, 2);
        paidAmount = Math.Round(paidAmount, 2);
        remainingAmount = Math.Round(remainingAmount, 2);
        var received = Math.Round(grandTotal - remainingAmount, 2);

        if (paidAmount == 0m && remainingAmount == grandTotal) return "Not Paid";
        if (paidAmount == grandTotal && remainingAmount == 0m) return "Fully Paid";
        if (paidAmount > 0m && remainingAmount > 0m && received == paidAmount) return "Partially Paid";
        return remainingAmount <= 0.005m ? "Fully Paid" :
               paidAmount > 0.005m ? "Partially Paid" : "Not Paid";
    }

    private static bool TryParseLegacyDate(string value, out DateTime date)
    {
        if (DateTime.TryParseExact(value?.Trim(), DateFormats, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out date))
        {
            date = date.Date;
            return true;
        }

        if (DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
        {
            date = date.Date;
            return true;
        }

        date = default;
        return false;
    }

    // Historic expirydate is VARCHAR(10) (MM-dd-yyyy); it means end of that
    // property-local day. New deadline_at has hour/minute, retained precisely.
    private static bool TryParseProvisionalDeadline(string raw, out DateTime expiry)
    {
        var value = (raw ?? string.Empty).Trim();
        if (DateTime.TryParseExact(value,
            new[] { "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-ddTHH:mm" },
            CultureInfo.InvariantCulture, DateTimeStyles.None, out expiry))
            return true;
        if (TryParseLegacyDate(value, out var day))
        {
            expiry = day.Date.AddDays(1).AddTicks(-1);
            return true;
        }
        expiry = default;
        return false;
    }

    private static string DisplayStatus(string status, DateTime arrival, DateTime today)
    {
        var s = (status ?? string.Empty).Trim().ToLowerInvariant();
        if (s is "check in" or "checked in" or "checkin") return "In house";
        if (s is "check out" or "checked out" or "checkout") return "Checked out";
        if (s is "provisional" or "tentative") return "Tentative";
        if (s == "reservation" && arrival.Date <= today.Date) return "Due to arrive";
        return "Confirmed";
    }

    private static bool IsCheckedOutStatus(string status)
    {
        var s = (status ?? string.Empty).Trim().ToLowerInvariant();
        return s is "check out" or "checked out" or "checkout";
    }

    private static bool IsCancelledStatus(string status)
    {
        var s = (status ?? string.Empty).Trim().ToLowerInvariant();
        return s is "cancelled" or "canceled";
    }

    private static bool IsClosedStatus(string status)
    {
        var s = (status ?? string.Empty).Trim().ToLowerInvariant();
        return s is "check out" or "checked out" or "checkout" or "cancelled" or "canceled";
    }

    // Batch only the visible, authorized reservation IDs. SQL never returns a full
    // card number, CVV, or provider token to the calendar application.
    public static async Task<Dictionary<string, FrontDeskVirtualCardDto>> LoadVirtualCardSummariesAsync(
        string connectionString, string hotelId, IReadOnlyCollection<string> regIds, CancellationToken ct)
    {
        var result = new Dictionary<string, FrontDeskVirtualCardDto>(StringComparer.OrdinalIgnoreCase);
        var ids = regIds.Select(NormalizeRegId).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (ids.Length == 0) return result;
        try
        {
            await using var cn = new SqlConnection(connectionString);
            await cn.OpenAsync(ct);
            foreach (var batch in ids.Chunk(400))
            {
                await using var cmd = cn.CreateCommand();
                cmd.CommandTimeout = 15;
                cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
                var names = batch.Select((id, i) =>
                {
                    var name = "@reg" + i.ToString(CultureInfo.InvariantCulture);
                    cmd.Parameters.Add(name, SqlDbType.VarChar, 100).Value = id;
                    return name;
                }).ToArray();
                var list = string.Join(",", names);
                cmd.CommandText = @"
;WITH G AS (
    SELECT reg_id, CONVERT(nvarchar(20),is_virtual) AS is_virtual,
           CONVERT(nvarchar(max),card_number) AS card_number,
           CONVERT(nvarchar(max),card_type) AS card_type,
           CONVERT(nvarchar(max),cardholder_name) AS cardholder_name,
           CONVERT(nvarchar(max),expiration_date) AS expiration_date,
           CONVERT(nvarchar(max),pmid) AS pmid,
           ROW_NUMBER() OVER(PARTITION BY reg_id ORDER BY ID DESC) rn
    FROM dbo.GuestInformationLogTB WHERE hotel_id=@hotel AND reg_id IN (" + list + @")
), N AS (
    SELECT reg_id, CONVERT(nvarchar(20),is_virtual) AS is_virtual,
           CONVERT(nvarchar(max),card_number) AS card_number,
           CONVERT(nvarchar(max),card_type) AS card_type,
           CONVERT(nvarchar(max),cardholder_name) AS cardholder_name,
           CONVERT(nvarchar(max),expiration_date) AS expiration_date,
           CONVERT(nvarchar(max),pmid) AS pmid,
           ROW_NUMBER() OVER(PARTITION BY reg_id ORDER BY ID DESC) rn
    FROM dbo.NewReservationsTB WHERE hotel_id=@hotel AND reg_id IN (" + list + @")
), Candidates AS (
    SELECT 1 AS priority, reg_id, is_virtual, card_number, card_type, cardholder_name, expiration_date, pmid FROM G WHERE rn=1
    UNION ALL
    SELECT 2, reg_id, is_virtual, card_number, card_type, cardholder_name, expiration_date, pmid FROM N WHERE rn=1
), SafeCards AS (
    SELECT priority, reg_id,
           CASE WHEN LEN(c.Pan) BETWEEN 4 AND 19
                  AND c.Pan COLLATE Latin1_General_100_BIN2 NOT LIKE '%[^0-9*Xx]%'
                  AND RIGHT(c.Pan,4) COLLATE Latin1_General_100_BIN2 NOT LIKE '%[^0-9]%'
                  AND (LEN(c.Pan)=4 OR LEN(c.Pan)>=12)
                THEN RIGHT(c.Pan,4) ELSE '' END AS Last4,
           CASE WHEN LOWER(LTRIM(RTRIM(CONVERT(nvarchar(50),card_type)))) IN
               ('visa','mastercard','master card','amex','american express','discover','maestro','jcb','diners','unionpay')
                THEN LTRIM(RTRIM(CONVERT(nvarchar(50),card_type))) ELSE '' END AS Brand,
           CASE WHEN LEN(CONVERT(nvarchar(max),cardholder_name))<=100
                 AND CONVERT(nvarchar(max),cardholder_name) NOT LIKE '%[0-9][0-9][0-9][0-9]%'
                 AND LOWER(LTRIM(RTRIM(CONVERT(nvarchar(100),cardholder_name)))) NOT IN ('n/a','na','not-available','null','none','unknown')
                THEN LTRIM(RTRIM(CONVERT(nvarchar(100),cardholder_name))) ELSE '' END AS Holder,
           CASE WHEN LEN(LTRIM(RTRIM(CONVERT(nvarchar(max),expiration_date)))) BETWEEN 4 AND 10
                  AND LTRIM(RTRIM(CONVERT(nvarchar(max),expiration_date))) COLLATE Latin1_General_100_BIN2 NOT LIKE '%[^0-9/-]%'
                THEN LTRIM(RTRIM(CONVERT(nvarchar(10),expiration_date))) ELSE '' END AS Expiry,
           CAST(CASE WHEN LEFT(LTRIM(RTRIM(CONVERT(nvarchar(200),pmid))),3)='pm_' AND LEN(LTRIM(RTRIM(CONVERT(nvarchar(200),pmid))))>3
                     THEN 1 ELSE 0 END AS bit) AS HasMethod
    FROM Candidates
    CROSS APPLY (SELECT REPLACE(REPLACE(LTRIM(RTRIM(CONVERT(nvarchar(max),card_number))),' ',''),'-','') AS Pan) c
    WHERE LOWER(LTRIM(RTRIM(CONVERT(nvarchar(20),is_virtual)))) IN ('true','1','yes')
), Ranked AS (
    SELECT *,ROW_NUMBER() OVER(PARTITION BY reg_id ORDER BY priority) AS rn
    FROM SafeCards WHERE Last4<>'' OR HasMethod=1
)
SELECT reg_id,Last4,Brand,Holder,Expiry,HasMethod FROM Ranked WHERE rn=1;";
                await using var rd = await cmd.ExecuteReaderAsync(ct);
                foreach (var id in batch) result[id] = new FrontDeskVirtualCardDto();
                while (await rd.ReadAsync(ct))
                {
                    var last4 = S(rd, "Last4");
                    if (last4.Length != 4 || last4.Any(c => c < '0' || c > '9')) last4 = "";
                    var hasMethod = B(rd, "HasMethod");
                    result[NormalizeRegId(S(rd, "reg_id"))] = new FrontDeskVirtualCardDto
                    {
                        Available = last4.Length == 4 || hasMethod,
                        Last4 = last4,
                        Brand = S(rd, "Brand"),
                        Holder = S(rd, "Holder"),
                        Expiry = S(rd, "Expiry"),
                        HasSavedPaymentMethod = hasMethod
                    };
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (SqlException)
        {
            // Optional card metadata may not prevent normal calendar/checkout use.
            // Do not misreport a database lookup failure as a missing card.
            result.Clear();
            foreach (var id in ids) result[id] = new FrontDeskVirtualCardDto { LookupFailed = true };
        }
        return result;
    }

    private async Task<Dictionary<string, string>> LoadNotebookDetailsAsync(
        string hotelId,
        IReadOnlyCollection<string> visibleRegIds,
        CancellationToken ct)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var ids = (visibleRegIds ?? Array.Empty<string>())
            .Select(NormalizeRegId)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (ids.Count == 0) return result;

        try
        {
            await using var cn = new SqlConnection(_connectionString);
            await cn.OpenAsync(ct);

            // Reuse the existing batched notebook lookup; return the note text
            // too, so hover cards need no new SQL requests per reservation.
            const int batchSize = 400;
            for (var offset = 0; offset < ids.Count; offset += batchSize)
            {
                var batch = ids.Skip(offset).Take(batchSize).ToList();
                await using var cmd = cn.CreateCommand();
                cmd.CommandTimeout = 15;
                cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId.Trim();

                var parameterNames = new List<string>(batch.Count);
                for (var i = 0; i < batch.Count; i++)
                {
                    var parameterName = "@reg" + i.ToString(CultureInfo.InvariantCulture);
                    parameterNames.Add(parameterName);
                    cmd.Parameters.Add(parameterName, SqlDbType.VarChar, 100).Value = batch[i];
                }

                cmd.CommandText = @"
SELECT CONVERT(varchar(100),reg_id) AS reg_id,
       CONVERT(nvarchar(max),description) AS fdo_notes
FROM dbo.GuestNoteBook WITH (READPAST)
WHERE hotel_id=@hotel
  AND reg_id IN (" + string.Join(",", parameterNames) + @")
  AND ISNULL(CONVERT(nvarchar(max),description),N'') <> N'';";

                await using var rd = await cmd.ExecuteReaderAsync(ct);
                while (await rd.ReadAsync(ct))
                {
                    var regId = NormalizeRegId(S(rd, "reg_id"));
                    if (!string.IsNullOrWhiteSpace(regId))
                    {
                        var note = S(rd, "fdo_notes");
                        if (!string.IsNullOrWhiteSpace(note)) result[regId] = note;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            // Indicator lookup is deliberately non-fatal, matching WebForms.
            _logger.Debug(ex, "Calendar notebook hover lookup skipped.");
        }

        return result;
    }

    private async Task<HashSet<string>> LoadRoomChangedIndicatorRegIdsAsync(
        string hotelId,
        IReadOnlyCollection<string> visibleRegIds,
        CancellationToken ct)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visible = new HashSet<string>(
            (visibleRegIds ?? Array.Empty<string>())
                .Select(NormalizeRegId)
                .Where(x => !string.IsNullOrWhiteSpace(x)),
            StringComparer.OrdinalIgnoreCase);

        if (visible.Count == 0) return result;

        try
        {
            await using var cn = new SqlConnection(_connectionString);
            await cn.OpenAsync(ct);
            await using var cmd = new SqlCommand(@"
SELECT DISTINCT
       LTRIM(RTRIM(CONVERT(varchar(100),RegID))) AS RegID
FROM dbo.RoomChangeLogTB WITH (READPAST)
WHERE HotelID=@hotel
  AND RegID IS NOT NULL
  AND LTRIM(RTRIM(CONVERT(varchar(100),RegID)))<>'';", cn)
            {
                CommandTimeout = 15
            };
            cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId.Trim();

            await using var rd = await cmd.ExecuteReaderAsync(ct);
            while (await rd.ReadAsync(ct))
            {
                var regId = NormalizeRoomChangeIndicatorRegId(S(rd, "RegID"));
                if (regId.Length > 0 && visible.Contains(regId)) result.Add(regId);
            }
        }
        catch (Exception ex)
        {
            // The old page also allowed the calendar to load when this optional
            // lookup failed. Preserve that behaviour in MVC.
            _logger.Debug(ex, "Calendar room-change indicator lookup skipped.");
        }

        return result;
    }

    private static string NormalizeRoomChangeIndicatorRegId(string? value)
    {
        var v = NormalizeRegId(value);
        if (v.Length == 0) return string.Empty;

        return v.ToUpperInvariant() switch
        {
            "A" or "B" or "D" or "O" or "CO" or "R" or "P" or
            "AVAILABLE" or "DIRTY" or "BLOCKED" or
            "CHECK IN" or "CHECK OUT" or "CHECKIN" or "CHECKOUT" or
            "PROVISIONAL" or "RESERVATION" or "⛔" => string.Empty,
            _ => v
        };
    }

    private static string NormalizeRegId(string? value)
    {
        var v = (value ?? string.Empty).Trim();
        return v.EndsWith("_R", StringComparison.OrdinalIgnoreCase) ? v[..^2].Trim() : v;
    }

    private static string LegacyDate(DateTime date) => date.ToString("MM-dd-yyyy", CultureInfo.InvariantCulture);
    private static string FirstNonEmpty(params string[] values) => values.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)) ?? string.Empty;
    private static void EnsureSession(string hotelId, string userId)
    {
        if (string.IsNullOrWhiteSpace(hotelId) || string.IsNullOrWhiteSpace(userId))
            throw new UnauthorizedAccessException("Hotel session is missing.");
    }

    private static int Ordinal(SqlDataReader rd, string name)
    {
        for (var i = 0; i < rd.FieldCount; i++) if (rd.GetName(i).Equals(name, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }
    private static string S(SqlDataReader rd, string name)
    {
        var i = Ordinal(rd, name); return i < 0 || rd.IsDBNull(i) ? string.Empty : Convert.ToString(rd.GetValue(i), CultureInfo.InvariantCulture)?.Trim() ?? string.Empty;
    }
    private static int I(SqlDataReader rd, string name)
    {
        var i = Ordinal(rd, name); if (i < 0 || rd.IsDBNull(i)) return 0;
        return int.TryParse(Convert.ToString(rd.GetValue(i), CultureInfo.InvariantCulture), NumberStyles.Any, CultureInfo.InvariantCulture, out var v) ? v : 0;
    }
    private static decimal M(SqlDataReader rd, string name)
    {
        var i = Ordinal(rd, name); if (i < 0 || rd.IsDBNull(i)) return 0m;
        return decimal.TryParse(Convert.ToString(rd.GetValue(i), CultureInfo.InvariantCulture), NumberStyles.Any, CultureInfo.InvariantCulture, out var v) ? v : 0m;
    }
    private static bool B(SqlDataReader rd, string name)
    {
        var i = Ordinal(rd, name); if (i < 0 || rd.IsDBNull(i)) return false;
        var o = rd.GetValue(i); if (o is bool b) return b;
        if (int.TryParse(Convert.ToString(o, CultureInfo.InvariantCulture), out var n)) return n != 0;
        return bool.TryParse(Convert.ToString(o, CultureInfo.InvariantCulture), out var v) && v;
    }
    private static DateTime? D(SqlDataReader rd, string name)
    {
        var i = Ordinal(rd, name); if (i < 0 || rd.IsDBNull(i)) return null;
        var o = rd.GetValue(i); if (o is DateTime dt) return dt.Date;
        var s = Convert.ToString(o, CultureInfo.InvariantCulture)?.Trim(); if (string.IsNullOrWhiteSpace(s)) return null;
        if (DateTime.TryParseExact(s, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var exact)) return exact.Date;
        return DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ? parsed.Date : null;
    }
    private static DateTime? DTime(SqlDataReader rd, string name)
    {
        var i = Ordinal(rd, name); if (i < 0 || rd.IsDBNull(i)) return null;
        var o = rd.GetValue(i); if (o is DateTime dt) return dt;
        return DateTime.TryParse(Convert.ToString(o, CultureInfo.InvariantCulture), CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ? parsed : null;
    }

    private sealed class BookingRow
    {
        public int PaymentId { get; init; }
        public string RegId { get; init; } = string.Empty;
        public string RoomNo { get; init; } = string.Empty;
        public string CategoryId { get; init; } = string.Empty;
        public string CategoryName { get; init; } = string.Empty;
        public DateTime Arrival { get; init; }
        public DateTime Departure { get; init; }
        public DateTime? ActualCheckoutDate { get; init; }
        public string Status { get; init; } = string.Empty;
        public decimal Rate { get; init; }
        public decimal Gst { get; init; }
        public decimal Bed { get; init; }
        public decimal Discount { get; init; }
        public decimal Total { get; init; }
    }
}
