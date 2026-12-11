using System.Data;
using Microsoft.Data.SqlClient;
using Orapmshms.Models;

namespace Orapmshms.Services;

public sealed partial class DashboardService
{
    // Dashboard menu 722 is confirmed by the supplied PageActionsTB export.
    // Read action_name (machine identifier), not the display text.
    // Staff never inherit property grants. Primary hotel/main accounts may.
    private const string FinanceLayoutPermissionsSql = @"
DECLARE @accountHotel varchar(100), @accountRole varchar(100);
SELECT TOP (1) @accountHotel=CONVERT(varchar(100),a.hotel_id),
    @accountRole=LOWER(LTRIM(RTRIM(ISNULL(a.role,''))))
FROM dbo.Hms_accounts a
WHERE CONVERT(varchar(100),a.user_id)=@user
  AND UPPER(LTRIM(RTRIM(ISNULL(a.activestatus,''))))='ACTIVE'
  AND (CONVERT(varchar(100),a.hotel_id) IN (@hotel,'-1')
       OR EXISTS (SELECT 1 FROM dbo.UserHotelAccess h
         WHERE CONVERT(varchar(100),h.userid)=@user AND CONVERT(varchar(100),h.HotelId)=@hotel))
ORDER BY CASE WHEN CONVERT(varchar(100),a.hotel_id)=@hotel THEN 0
              WHEN CONVERT(varchar(100),a.hotel_id)='-1' THEN 1 ELSE 2 END;
SELECT CASE WHEN @accountHotel IS NULL THEN 0 ELSE 1 END;
SELECT pa.action_name, hp.is_allowed AS property_allowed,
    CASE WHEN up.is_allowed IS NOT NULL THEN up.is_allowed
         WHEN @accountHotel='-1' OR @accountRole='hotel' THEN COALESCE(hp.is_allowed,gp.is_allowed,0)
         ELSE 0 END AS user_allowed
FROM dbo.PageActionsTB pa
OUTER APPLY (SELECT TOP (1) u.is_allowed FROM dbo.UserActionPermissionsTB u
    WHERE u.menuid=pa.menuid AND u.action_id=pa.action_id AND ISNULL(u.is_active,0)=1
      AND CONVERT(varchar(100),u.hotel_id)=@hotel
      AND LOWER(LTRIM(RTRIM(ISNULL(u.permission_for,''))))='hotel'
    ORDER BY ISNULL(u.updated_date,u.created_date) DESC,u.permission_id DESC) hp
OUTER APPLY (SELECT TOP (1) u.is_allowed FROM dbo.UserActionPermissionsTB u
    WHERE u.menuid=pa.menuid AND u.action_id=pa.action_id AND ISNULL(u.is_active,0)=1
      AND CONVERT(varchar(100),u.hotel_id)=@hotel AND CONVERT(varchar(100),u.user_id)=@user
      AND LOWER(LTRIM(RTRIM(ISNULL(u.permission_for,''))))<>'hotel'
    ORDER BY ISNULL(u.updated_date,u.created_date) DESC,u.permission_id DESC) up
OUTER APPLY (SELECT TOP (1) u.is_allowed FROM dbo.UserActionPermissionsTB u
    WHERE @accountHotel='-1' AND u.menuid=pa.menuid AND u.action_id=pa.action_id AND ISNULL(u.is_active,0)=1
      AND CONVERT(varchar(100),u.hotel_id)='-1' AND CONVERT(varchar(100),u.user_id)=@user
      AND LOWER(LTRIM(RTRIM(ISNULL(u.permission_for,''))))<>'hotel'
    ORDER BY ISNULL(u.updated_date,u.created_date) DESC,u.permission_id DESC) gp
WHERE pa.menuid=722 AND ISNULL(pa.is_active,0)=1 AND @accountHotel IS NOT NULL
  AND LOWER(LTRIM(RTRIM(pa.action_name))) IN ('viewreceiptbaseddashboard','viewrevenuebaseddashboard',
    'viewpaymentsreceived','viewroomrent','viewextras','viewvatgst','viewexpenses','viewnetprofitloss','viewnetrevenue');";

    // Receipt-based financial mode assumes a uniform configured inclusive rate.
    // Use the exact same signed payment ledger and dates as the original Dashboard.
    private static readonly string ReceiptTaxSql = @"
DECLARE @vat_pct decimal(18,2)=NULL;
SELECT TOP (1)
    @vat_pct=TRY_CONVERT(decimal(18,2),COALESCE(NULLIF(LTRIM(RTRIM(CONVERT(varchar(50),vat))),''),
                         NULLIF(LTRIM(RTRIM(CONVERT(varchar(50),gst))),'')))
FROM dbo.taxes WHERE hotel_id=@hotel ORDER BY id DESC;
" + HotelPaymentLedgerSql.Prefix + @"
SELECT @vat_pct AS configured_rate, COALESCE(SUM(amount),0) AS receipt_total
FROM PaymentLedger
WHERE tx_date BETWEEN @startDate AND @today;";

    // Preserve the existing optional receipt-mode charge breakdown. Revenue mode
    // instead consumes RoomWiseRevenueService.DashboardTotalsSql.
    private const string ReceiptBreakdownSql = @"
;WITH Raw AS (
    SELECT LOWER(LTRIM(RTRIM(ISNULL(p.descr,'')))) AS descr,
      LOWER(LTRIM(RTRIM(ISNULL(p.[Type],'')))) AS kind,
      LOWER(LTRIM(RTRIM(ISNULL(p.res_status,'')))) AS stay_status,
      COALESCE(TRY_CONVERT(date,p.ArrivalDate,110),TRY_CONVERT(date,p.ArrivalDate,23),TRY_CONVERT(date,p.ArrivalDate,103),TRY_CONVERT(date,p.ArrivalDate)) AS arr,
      COALESCE(TRY_CONVERT(date,p.DepartureDate,110),TRY_CONVERT(date,p.DepartureDate,23),TRY_CONVERT(date,p.DepartureDate,103),TRY_CONVERT(date,p.DepartureDate)) AS dep,
      COALESCE(TRY_CONVERT(date,p.currentdate,103),TRY_CONVERT(date,p.currentdate,110),TRY_CONVERT(date,p.currentdate)) AS posted,
      TRY_CONVERT(decimal(18,2),NULLIF(LTRIM(RTRIM(CONVERT(varchar(100),p.Rate))),'')) AS rate,
      TRY_CONVERT(decimal(18,2),COALESCE(NULLIF(LTRIM(RTRIM(CONVERT(varchar(100),p.discount))),''),'0')) AS discount,
      TRY_CONVERT(decimal(18,2),COALESCE(NULLIF(LTRIM(RTRIM(CONVERT(varchar(100),p.GST))),''),'0')) AS vat,
      TRY_CONVERT(decimal(18,2),COALESCE(NULLIF(LTRIM(RTRIM(CONVERT(varchar(100),p.Bed))),''),'0')) AS bed,
      TRY_CONVERT(decimal(18,2),COALESCE(NULLIF(LTRIM(RTRIM(CONVERT(varchar(100),p.totalamount))),''),'0')) AS total,
      TRY_CONVERT(decimal(18,2),COALESCE(NULLIF(LTRIM(RTRIM(CONVERT(varchar(100),p.Charge))),''),'0')) AS charge
    FROM dbo.Payments p WHERE p.hotel_id=@hotel
), Eligible AS (
    SELECT * FROM Raw WHERE stay_status NOT IN ('cancel','cancelled','canceled','no show','noshow','no-show')
       AND descr<>'' AND descr NOT IN ('refund','room security','security deposit','security refund')
       AND kind NOT IN ('refund','discount offers')
), RoomSlices AS (
    SELECT *, DATEDIFF(day,arr,dep) AS nights,
      DATEDIFF(day,arr,CASE WHEN arr>@from THEN arr ELSE @from END) AS first_night,
      DATEDIFF(day,arr,CASE WHEN dep<DATEADD(day,1,@to) THEN dep ELSE DATEADD(day,1,@to) END) AS last_night
    FROM Eligible WHERE descr='room rent' AND dep>arr AND arr<=@to AND dep>@from
), RoomValues AS (
    SELECT CAST(ROUND((rate-discount)*last_night/NULLIF(nights,0),2)-ROUND((rate-discount)*first_night/NULLIF(nights,0),2) AS decimal(18,2)) AS net,
      CAST(ROUND(vat*last_night/NULLIF(nights,0),2)-ROUND(vat*first_night/NULLIF(nights,0),2) AS decimal(18,2)) AS vat,
      CASE WHEN rate IS NULL OR discount IS NULL OR vat IS NULL OR bed IS NULL THEN 1 ELSE 0 END AS invalid
    FROM RoomSlices
), ExtraValues AS (
    SELECT CASE WHEN total=0 AND charge<>0 THEN charge ELSE total END-bed AS gross,
      vat,CASE WHEN total IS NULL OR charge IS NULL OR bed IS NULL OR vat IS NULL THEN 1 ELSE 0 END AS invalid
    FROM Eligible WHERE descr<>'room rent' AND posted BETWEEN @from AND @to
), MissingDates AS (
    SELECT COUNT(*) AS invalid FROM Eligible
    WHERE (descr='room rent' AND (arr IS NULL OR dep IS NULL OR dep<=arr) AND posted BETWEEN @from AND @to)
       OR (descr<>'room rent' AND posted IS NULL AND (ISNULL(total,0)<>0 OR ISNULL(charge,0)<>0 OR ISNULL(vat,0)<>0))
)
SELECT COALESCE((SELECT SUM(net+vat) FROM RoomValues),0) AS room_gross,
       COALESCE((SELECT SUM(gross) FROM ExtraValues),0) AS extra_gross,
       COALESCE((SELECT SUM(vat) FROM RoomValues),0)+COALESCE((SELECT SUM(vat) FROM ExtraValues),0) AS vat,
       COALESCE((SELECT SUM(invalid) FROM RoomValues),0)+COALESCE((SELECT SUM(invalid) FROM ExtraValues),0)+(SELECT invalid FROM MissingDates) AS invalid;";

    public async Task<DashboardFinanceLayoutViewModel> GetFinanceLayoutAsync(
        string hotelId, string userId, DashboardViewModel dashboard, CancellationToken ct)
    {
        var result = new DashboardFinanceLayoutViewModel();
        if (string.IsNullOrWhiteSpace(hotelId) || hotelId.Length>20 || string.IsNullOrWhiteSpace(userId) || userId.Length>100)
            return result;
        try
        {
            using var lease = await EnterDashboardSqlAsync(ct);
            await using var cn = new SqlConnection(_connectionString);
            await cn.OpenAsync(ct);
            var property = new Dictionary<string,bool>(StringComparer.OrdinalIgnoreCase);
            var user = new Dictionary<string,bool>(StringComparer.OrdinalIgnoreCase);
            await using (var cmd = new SqlCommand(FinanceLayoutPermissionsSql, cn) { CommandTimeout=10 })
            {
                cmd.Parameters.Add("@hotel",SqlDbType.VarChar,100).Value=hotelId;
                cmd.Parameters.Add("@user",SqlDbType.VarChar,100).Value=userId;
                await using var rd=await cmd.ExecuteReaderAsync(ct);
                if (!await rd.ReadAsync(ct) || Convert.ToInt32(rd[0])!=1) return result;
                if (!await rd.NextResultAsync(ct)) return result;
                while (await rd.ReadAsync(ct))
                {
                    var key=Convert.ToString(rd[0])?.Trim() ?? "";
                    bool Allowed(object v) => v!=DBNull.Value && (Convert.ToString(v)=="1" || string.Equals(Convert.ToString(v),"true",StringComparison.OrdinalIgnoreCase));
                    // Duplicate definitions cannot override a denial.
                    property[key]=Allowed(rd[1]) && (!property.TryGetValue(key,out var p) || p);
                    user[key]=Allowed(rd[2]) && (!user.TryGetValue(key,out var u) || u);
                }
            }
            bool Has(string key) => user.TryGetValue(key,out var allowed) && allowed;
            bool HotelHas(string key) => property.TryGetValue(key,out var allowed) && allowed;
            const string receiptMode="ViewReceiptBasedDashboard", revenueMode="ViewRevenueBasedDashboard";
            bool pr=HotelHas(receiptMode), pv=HotelHas(revenueMode);
            bool ur=Has(receiptMode), uv=Has(revenueMode);
            if ((pr && pv) || (!pr && !pv && ur && uv))
            { result.Notice="Financial layout permissions conflict. Enable only one layout."; return result; }
            if (pr || pv)
                result.Mode=pr && ur ? "receipts" : pv && uv ? "revenue" : "hidden";
            else if (ur || uv) result.Mode=ur ? "receipts" : "revenue";
            else result.Mode="legacy";
            if (result.Mode is "legacy" or "hidden") return result;
            result.CanViewPayments=Has("ViewPaymentsReceived");
            result.CanViewRent=Has("ViewRoomRent");
            result.CanViewExtras=Has("ViewExtras");
            result.CanViewTax=Has("ViewVATGST");
            result.CanViewExpenses=Has("ViewExpenses");
            result.CanViewNet=Has(result.Mode=="receipts" ? "ViewNetProfitLoss" : "ViewNetRevenue");
            if (result.Mode=="revenue" || result.CanViewRent || result.CanViewExtras)
            {
                bool isRevenueMode = result.Mode == "revenue";
                // Share the report feed, not a second interpretation of Payments.
                // No search/source restriction: the dashboard covers all sources.
                await using var cmd=new SqlCommand(isRevenueMode ? RoomWiseRevenueService.DashboardTotalsSql : ReceiptBreakdownSql,cn)
                    {CommandTimeout=isRevenueMode ? 120 : 25};
                if (isRevenueMode) cmd.Parameters.Add("@source",SqlDbType.NVarChar,150).Value="";
                cmd.Parameters.Add("@hotel",SqlDbType.VarChar,20).Value=hotelId;
                cmd.Parameters.Add("@from",SqlDbType.Date).Value=dashboard.FilterStartDate.Date;
                cmd.Parameters.Add("@to",SqlDbType.Date).Value=dashboard.FilterEndDate.Date;
                await using var rd=await cmd.ExecuteReaderAsync(ct);
                if (await rd.ReadAsync(ct) && (isRevenueMode || Convert.ToInt32(rd[3])==0))
                {
                    var room=Convert.ToDecimal(rd[0]); var extras=Convert.ToDecimal(rd[1]); var vat=Convert.ToDecimal(rd[2]);
                    if (result.CanViewRent) result.Rent=room;
                    if (result.CanViewExtras) result.Extras=extras;
                    if (isRevenueMode)
                    {
                        if (Convert.ToInt32(rd[3])>0)
                            _logger.LogInformation("Dashboard revenue hotel {HotelId}: {ExcludedCount} entries without a valid room assignment excluded using Room-wise Revenue Report rules.",hotelId,Convert.ToInt32(rd[3]));
                        result.GrossRevenue=room+extras;
                        if (result.CanViewTax) result.Vat=vat;
                        if (result.CanViewNet) result.Net=room+extras-vat-dashboard.ExpensesLast30;
                    }
                }
                else result.Notice="Some charge data could not be reconciled. Charge totals are unavailable.";
            }
            if (result.Mode=="receipts" && (result.CanViewTax || result.CanViewNet))
            {
                await using var cmd=new SqlCommand(ReceiptTaxSql,cn){CommandTimeout=25};
                cmd.Parameters.Add("@hotel",SqlDbType.VarChar,20).Value=hotelId;
                cmd.Parameters.Add("@startDate",SqlDbType.Date).Value=dashboard.FilterStartDate.Date;
                cmd.Parameters.Add("@today",SqlDbType.Date).Value=dashboard.FilterEndDate.Date;
                await using var rd=await cmd.ExecuteReaderAsync(ct);
                if (!await rd.ReadAsync(ct)) throw new InvalidOperationException("Receipt tax totals are missing.");
                decimal? configuredRate=rd.IsDBNull(0) ? null : Convert.ToDecimal(rd[0]);
                decimal ledgerTotal=Convert.ToDecimal(rd[1]);
                // Display the same fresh signed receipts used by the tax calculation.
                // Never modify the shared cached DashboardViewModel.
                if (result.CanViewPayments) result.ReceiptTotal=ledgerTotal;
                void AddNotice(string message)
                {
                    result.Notice=string.IsNullOrWhiteSpace(result.Notice) ? message : result.Notice+" "+message;
                }
                if (configuredRate.HasValue && configuredRate.Value>=0m && configuredRate.Value<=100m)
                {
                    decimal rate=configuredRate.Value;
                    // Extract inclusive tax once from the selected period total.
                    // No reservation-level allocation, saved tax mix or unmatched bill fallback.
                    // Signed refunds reduce the receipt total; an explicit zero rate is valid.
                    decimal tax=Math.Round(ledgerTotal * rate / (100m + rate),2,MidpointRounding.AwayFromZero);
                    if (result.CanViewTax) result.Vat=tax;
                    if (result.CanViewNet) result.Net=ledgerTotal-tax-dashboard.ExpensesLast30;
                    // This is a uniform-rate management estimate, not a per-invoice VAT audit.
                    result.ReceiptTaxEstimated=true;
                }
                else
                {
                    AddNotice("VAT/GST and net result are unavailable: check the property's configured VAT/GST rate.");
                    _logger.LogWarning("Dashboard inclusive VAT hotel {HotelId}: configured VAT/GST rate is missing or invalid.",hotelId);
                }
                if (ledgerTotal!=dashboard.RevenueLast30)
                {
                    AddNotice("Payments Received was recalculated from the current ledger for this financial overview; other dashboard figures may still reflect the cached snapshot.");
                    _logger.LogInformation("Dashboard inclusive VAT hotel {HotelId}: current ledger differs from cached receipts.",hotelId);
                }
            }
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,"Dashboard finance layouts could not load for hotel {HotelId}.",hotelId);
            result.Rent=result.Extras=result.GrossRevenue=result.Vat=result.Net=result.ReceiptTotal=null;
            result.ReceiptTaxEstimated=false;
            result.Notice="Financial overview could not be loaded. Please refresh or check the server log.";
            return result;
        }
    }
}
