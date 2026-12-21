using System.Data;
using System.Globalization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Orapmshms.Models;
using Orapmshms.Services;
using Orapmshms.Services.AvailabilityJobs;

namespace Orapmshms.Controllers;

[Authorize]
[Route("CompanyLedger")]
[ResponseCache(NoStore=true,Location=ResponseCacheLocation.None)]
public sealed class CompanyLedgerController : Controller
{
    private readonly IPmsMasterService _master;
    private readonly IHotelClock _clock;
    private readonly string _connection;
    private readonly ILogger<CompanyLedgerController> _logger;
    public CompanyLedgerController(IPmsMasterService master,IHotelClock clock,IConfiguration configuration,ILogger<CompanyLedgerController> logger)
    {
        _master=master; _clock=clock; _logger=logger;
        _connection=configuration.GetConnectionString("con")??throw new InvalidOperationException("ConnectionStrings:con is missing.");
    }
    public sealed record CompanyRow(string Id,string Name,bool Active,bool Credit);
    public sealed record LedgerRow(string Id,string Type,string? InvoiceId,string RegId,string Guest,string Company,
        string Address,string TaxNumber,DateTime Date,decimal Debit,decimal Credit,string Method,string Reference,
        string Description,decimal? FolioTotal,decimal? GuestPaid,string CreatedBy,DateTime CreatedUtc,string VisitId="");
    public sealed record CompanyBooking(string RegId,string Guest,DateTime? Arrival,DateTime? Departure,
        DateTime? Created,string Status,decimal? Total,decimal? GuestPaid,decimal? GuestBalance,string? InvoiceId,string VisitId="",string? InvoiceUrl=null,bool NeedsReview=false,bool Payable=true);
    public sealed record PageData(string HotelId,string HotelName,string Currency,bool ReadOnly,DateTime Today,IReadOnlyList<CompanyRow> Companies, PaymentOptions Payment);
    public sealed record PaymentOptions(bool Manual,bool Online,bool Pdq,string CurrencyCode);
    private static bool Council(PmsMasterViewModel s)=>string.Equals(s.Role?.Trim(),"Council",StringComparison.OrdinalIgnoreCase);

    // Match the menu's compact page-name convention, including the existing
    // company_ledger spelling. Exact ledger page only; never match a substring,
    // external URL or child action such as /Data.
    internal static bool IsLedgerPage(string? pageName)
    {
        var value=(pageName??"").Trim();
        var query=value.IndexOfAny(new[]{'?','#'});
        if(query>=0)value=value[..query];
        if(value.StartsWith("//",StringComparison.Ordinal)||value.Contains('\\'))return false;
        var path=value.Trim('/').Split('/',StringSplitOptions.RemoveEmptyEntries);
        if(path.Length==0||path.Length>2||
            (path.Length==2&&!path[1].Equals("Index",StringComparison.OrdinalIgnoreCase)))return false;
        var name=path[0].Trim();
        if(name.EndsWith(".aspx",StringComparison.OrdinalIgnoreCase))name=name[..^5];
        name=new string(name.Where(char.IsLetterOrDigit).ToArray());
        return name.Equals("CompanyLedger",StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasValidHotelSession(PmsMasterViewModel s)=>
        s.IsValidSession&&s.IsActiveAccount&&!s.SubscriptionExpired&&!string.IsNullOrWhiteSpace(s.HotelId)
        &&s.HotelId!="-1"&&!string.IsNullOrWhiteSpace(s.UserId);

    internal static bool CanAccess(PmsMasterViewModel s)
    {
        if(!HasValidHotelSession(s))return false;
        static bool IsLedger(PmsNavigationItem i)=>IsLedgerPage(i.PageName);
        // Preserve the existing page permission: a linked Council account must
        // still have the ledger assigned. A missing assignment is not logout.
        return s.Role.Equals("hotel",StringComparison.OrdinalIgnoreCase)||s.Role.Equals("SuperUser",StringComparison.OrdinalIgnoreCase)
            ||s.LeftNavigation.SelectMany(x=>x.Items).Any(IsLedger)||s.TopNavigation.Any(IsLedger);
    }
    private static SqlCommand Command(SqlConnection cn,SqlTransaction? tx,PmsMasterViewModel s,string sql,long companyId=0)
    {
        var cmd=new SqlCommand(sql,cn,tx);
        cmd.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=s.HotelId;
        cmd.Parameters.Add("@user",SqlDbType.NVarChar,150).Value=s.UserId;
        cmd.Parameters.Add("@client",SqlDbType.Bit).Value=Council(s);
        cmd.Parameters.Add("@company",SqlDbType.BigInt).Value=companyId;
        return cmd;
    }
    // Match the invoice controller: an ambiguous user-to-company link must
    // never grant access, even if the duplicate mapping is in another hotel.
    private const string ScopeWhere=@"hotel_id=@hotel AND (@client=0 OR
      (account_user_id=@user AND (SELECT COUNT_BIG(*) FROM dbo.CompaniesTB linked WHERE linked.account_user_id=@user)=1))";
    private async Task<List<CompanyRow>> Companies(SqlConnection cn,SqlTransaction? tx,PmsMasterViewModel s,CancellationToken ct)
    {
        await using var cmd=Command(cn,tx,s,"SELECT id,company,ISNULL(is_active,1),ISNULL(allow_credit,0) FROM dbo.CompaniesTB WHERE "+ScopeWhere+" ORDER BY company,id");
        var rows=new List<CompanyRow>();
        await using var rd=await cmd.ExecuteReaderAsync(ct);
        while(await rd.ReadAsync(ct)) rows.Add(new(Convert.ToString(rd[0])!,Convert.ToString(rd[1])??"",Convert.ToBoolean(rd[2]),Convert.ToBoolean(rd[3])));
        // A company login is linked to exactly one company. Ambiguous mappings fail closed.
        if(Council(s)&&rows.Count!=1) rows.Clear();
        return rows;
    }
    // Bookings are a live operational list, not a second set of ledger entries.
    // A booking can be reserved for a company long before any company debt exists.
    private async Task<(List<CompanyBooking> Rows,string? Warning)> Bookings(
        SqlConnection cn,SqlTransaction tx,PmsMasterViewModel s,long companyId,string companyName,CancellationToken ct)
    {
        var rows=new List<CompanyBooking>();
        // Legacy booking masters store a company name rather than a numeric company id.
        // Never reveal bookings when a normalized name maps to multiple companies.
        await using(var unique=Command(cn,tx,s,@"
SELECT COUNT_BIG(*) FROM dbo.CompaniesTB
WHERE hotel_id=@hotel AND LOWER(LTRIM(RTRIM(ISNULL(company,''))))=LOWER(LTRIM(RTRIM(@name)));",companyId))
        {
            unique.Parameters.Add("@name",SqlDbType.NVarChar,250).Value=companyName;
            if(string.IsNullOrWhiteSpace(companyName)||Convert.ToInt64(await unique.ExecuteScalarAsync(ct))!=1)
                return (rows,"Booking lookup requires a unique company name in this hotel. Posted invoices and receipts are still available.");
        }

        await using var cmd=Command(cn,tx,s,@"
;WITH Candidates AS
(
    -- Prefilter candidate registration ids, but do not choose the company from a stale row.
    SELECT reg_id FROM dbo.NewReservationsTB WHERE hotel_id=@hotel
      AND (LOWER(LTRIM(RTRIM(ISNULL(Status,''))))=LOWER(LTRIM(RTRIM(@name)))
        OR LOWER(LTRIM(RTRIM(ISNULL(Agency,''))))=LOWER(LTRIM(RTRIM(@name))))
    UNION
    SELECT reg_id FROM dbo.GuestInformationLogTB WHERE hotel_id=@hotel
      AND (LOWER(LTRIM(RTRIM(ISNULL(Status,''))))=LOWER(LTRIM(RTRIM(@name)))
        OR LOWER(LTRIM(RTRIM(ISNULL(Agency,''))))=LOWER(LTRIM(RTRIM(@name))))
),
MasterRows AS
(
    SELECT 1 AS source_priority,g.id,g.reg_id,g.GuestName,g.LastName,g.Status,g.Agency,g.res_status,
       COALESCE(TRY_CONVERT(date,g.ArrivalDate,110),TRY_CONVERT(date,g.ArrivalDate,23),TRY_CONVERT(date,g.ArrivalDate,103)) AS arrival,
       COALESCE(TRY_CONVERT(date,g.DepartureDate,110),TRY_CONVERT(date,g.DepartureDate,23),TRY_CONVERT(date,g.DepartureDate,103)) AS departure,
       COALESCE(TRY_CONVERT(date,g.CreatedAt),TRY_CONVERT(date,g.CreatedDate,23),TRY_CONVERT(date,g.CreatedDate,110)) AS created,
       TRY_CONVERT(decimal(18,2),g.total_amount) AS master_total,
       TRY_CONVERT(decimal(18,2),g.advance_paid) AS master_paid, CONVERT(varchar(100),g.visit_id) AS visit_id
    FROM Candidates c
    CROSS APPLY (SELECT TOP(1) id,reg_id,GuestName,LastName,Status,Agency,res_status,ArrivalDate,DepartureDate,
      CreatedAt,CreatedDate,total_amount,advance_paid,visit_id FROM dbo.GuestInformationLogTB
      WHERE hotel_id=@hotel AND reg_id=c.reg_id ORDER BY id DESC) g
    UNION ALL
    SELECT 2,n.id,n.reg_id,n.GuestName,n.LastName,n.Status,n.Agency,n.res_status,
       COALESCE(TRY_CONVERT(date,n.ArrivalDate,110),TRY_CONVERT(date,n.ArrivalDate,23),TRY_CONVERT(date,n.ArrivalDate,103)),
       COALESCE(TRY_CONVERT(date,n.dept_date,110),TRY_CONVERT(date,n.dept_date,23),TRY_CONVERT(date,n.dept_date,103)),
       COALESCE(TRY_CONVERT(date,n.CreatedAt),TRY_CONVERT(date,n.CreatedDate,23),TRY_CONVERT(date,n.CreatedDate,110)),
       TRY_CONVERT(decimal(18,2),n.total_amount),TRY_CONVERT(decimal(18,2),n.advance_paid),CAST('' AS varchar(100))
    FROM Candidates c
    CROSS APPLY (SELECT TOP(1) id,reg_id,GuestName,LastName,Status,Agency,res_status,ArrivalDate,dept_date,
      CreatedAt,CreatedDate,total_amount,advance_paid FROM dbo.NewReservationsTB
      WHERE hotel_id=@hotel AND reg_id=c.reg_id ORDER BY id DESC) n
),
Ranked AS
(
    SELECT *,ROW_NUMBER() OVER(PARTITION BY reg_id ORDER BY source_priority,id DESC) AS rn
    FROM MasterRows WHERE NULLIF(LTRIM(RTRIM(CONVERT(varchar(100),reg_id))),'') IS NOT NULL
)
SELECT CONVERT(varchar(100),m.reg_id),
       LTRIM(RTRIM(CONCAT(ISNULL(m.GuestName,''),' ',ISNULL(m.LastName,'')))),
       m.arrival,m.departure,m.created,ISNULL(m.res_status,''),
       COALESCE(i.folio_total,p.total,NULLIF(m.master_total,0)) AS total,
       COALESCE(i.guest_paid,p.paid,m.master_paid) AS guest_paid,
       CASE WHEN i.id IS NOT NULL THEN CONVERT(decimal(18,2),0)
            WHEN p.remaining IS NOT NULL THEN p.remaining
            WHEN COALESCE(p.total,NULLIF(m.master_total,0)) IS NOT NULL
             AND COALESCE(p.paid,m.master_paid) IS NOT NULL
            THEN COALESCE(p.total,NULLIF(m.master_total,0))-COALESCE(p.paid,m.master_paid)
            ELSE NULL END AS guest_balance,
       CONVERT(varchar(30),i.id) AS invoice_id,COALESCE(i.visit_id,m.visit_id,'') AS visit_id
FROM Ranked m
-- Match the legacy agency/status resolver used in Check-In.
CROSS APPLY (SELECT CASE WHEN
  EXISTS(SELECT 1 FROM dbo.SourceTB x WHERE x.hotel_id=@hotel
     AND LOWER(LTRIM(RTRIM(ISNULL(x.source,''))))=LOWER(LTRIM(RTRIM(ISNULL(m.Status,'')))))
  AND NOT EXISTS(SELECT 1 FROM dbo.SourceTB x WHERE x.hotel_id=@hotel
     AND LOWER(LTRIM(RTRIM(ISNULL(x.source,''))))=LOWER(LTRIM(RTRIM(ISNULL(m.Agency,'')))))
  AND (EXISTS(SELECT 1 FROM dbo.CompaniesTB x WHERE x.hotel_id=@hotel
     AND LOWER(LTRIM(RTRIM(ISNULL(x.company,''))))=LOWER(LTRIM(RTRIM(ISNULL(m.Agency,'')))))
    OR NULLIF(LTRIM(RTRIM(ISNULL(m.Agency,''))),'') IS NULL)
  THEN m.Agency ELSE m.Status END AS company_name) resolved
OUTER APPLY (SELECT TOP(1)
  TRY_CONVERT(decimal(18,2),grand_total) AS total,
  TRY_CONVERT(decimal(18,2),paid_amount) AS paid,
  TRY_CONVERT(decimal(18,2),remaining_amount) AS remaining
  FROM dbo.PaymentsUpdateTB WHERE hotel_id=@hotel AND reg_id=m.reg_id ORDER BY id DESC) p
LEFT JOIN dbo.CompanyLedgerTB i ON i.hotel_id=@hotel AND i.reg_id=m.reg_id
 AND i.entry_type='Invoice'
WHERE m.rn=1
AND LOWER(LTRIM(RTRIM(ISNULL(resolved.company_name,''))))=LOWER(LTRIM(RTRIM(@name)))
AND (i.id IS NULL OR i.company_id=@company)
AND LOWER(REPLACE(REPLACE(LTRIM(RTRIM(ISNULL(m.res_status,''))),'-',''),' ','')) NOT IN ('cancelled','canceled','cancel','noshow')
AND NOT EXISTS(SELECT 1 FROM dbo.CancelledReservationsTB x WHERE x.hotel_id=@hotel AND x.reg_id=m.reg_id)
AND NOT EXISTS(SELECT 1 FROM dbo.NoShowTB x WHERE x.hotel_id=@hotel AND x.reg_id=m.reg_id)
ORDER BY m.created DESC,m.arrival DESC,m.reg_id DESC;",companyId);
        cmd.Parameters.Add("@name",SqlDbType.NVarChar,250).Value=companyName;
        await using var rd=await cmd.ExecuteReaderAsync(ct);
        while(await rd.ReadAsync(ct))
        {
            string Str(int c)=>Convert.ToString(rd[c])??"";
            DateTime? Date(int c)=>rd.IsDBNull(c)?null:rd.GetDateTime(c);
            decimal? Amount(int c)=>rd.IsDBNull(c)?null:rd.GetDecimal(c);
            rows.Add(new(Str(0),Str(1),Date(2),Date(3),Date(4),Str(5),Amount(6),Amount(7),Amount(8),rd.IsDBNull(9)?null:Str(9),Str(10)));
        }
        return (rows,null);
    }
    private static bool ScopeMatch(PmsMasterViewModel s,string? expected)=>string.Equals(s.HotelId,expected,StringComparison.Ordinal);
    private IActionResult Changed()=>Conflict(new{success=false,message="The selected hotel changed. Reopen the ledger."});
    // Returning Forbid() for a valid signed-in user triggers the application's
    // cookie AccessDeniedPath (/LoginHMS), whose GET clears the auth session.
    // Use a normal HTTP error response instead, without invoking cookie auth.
    private IActionResult LedgerMessage(string message,int statusCode=403)
    {
        Response.StatusCode=statusCode;
        ViewData["Title"]=statusCode==403?"Company ledger access":"Company ledger unavailable";
        return View("AccessDenied",(object)message);
    }
    private IActionResult LedgerDataDenied(string message)=>StatusCode(403,new{success=false,message});

    [HttpGet("")]
    [HttpGet("Index")]
    [HttpGet("/CompanyLedger.aspx")]
    [HttpGet("/Company_Ledger")]
    [HttpGet("/Company_Ledger/Index")]
    [HttpGet("/Company_Ledger.aspx")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var s=await _master.GetOrBuildAsync(HttpContext,ct);
        if(!CanAccess(s))
            return LedgerMessage("Your account is not assigned the Company Ledger page for this hotel. Please contact the hotel administrator.");
        try
        {
            await using var cn=new SqlConnection(_connection); await cn.OpenAsync(ct);
            var rows=await Companies(cn,null,s,ct);
            if(Council(s)&&rows.Count!=1)
                return LedgerMessage("Your login is not linked to exactly one company in this hotel. Please ask the hotel administrator to check your company account.");
            return View(new PageData(s.HotelId,s.HotelName,s.CurrencySymbol,Council(s),_clock.GetHotelToday(s.HotelId),rows,await GetPaymentOptions(s,ct)));
        }
        catch(SqlException ex)
        {
            _logger.LogWarning("Company ledger page read failed. SQL error {Error}.",ex.Number);
            return LedgerMessage("The company ledger is temporarily unavailable. Please ask the hotel administrator to verify the company ledger database setup.",503);
        }
    }
    [HttpGet("Data")]
    [HttpGet("/Company_Ledger/Data")]
    public async Task<IActionResult> Data(string expectedHotelId,long companyId,DateTime from,DateTime to,CancellationToken ct)
    {
        var s=await _master.GetOrBuildAsync(HttpContext,ct);
        if(!CanAccess(s)) return LedgerDataDenied("Your account does not have Company Ledger access for this hotel.");
        if(!ScopeMatch(s,expectedHotelId)) return Changed();
        if(companyId<=0||from==default||to==default||from.Date>to.Date||to.Date>_clock.GetHotelToday(s.HotelId)||!ModelState.IsValid)
            return BadRequest(new{success=false,message="Select a valid company and statement dates."});
        try
        {
            await using var cn=new SqlConnection(_connection);await cn.OpenAsync(ct);
            await using var tx=(SqlTransaction)await cn.BeginTransactionAsync(IsolationLevel.Serializable,ct);
            var companies=await Companies(cn,tx,s,ct);
            var selected=companies.SingleOrDefault(c=>c.Id==companyId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if(selected is null) return LedgerDataDenied("You do not have access to the selected company ledger.");
            var entries=new List<LedgerRow>();
            await using(var cmd=Command(cn,tx,s,@"
SELECT id,entry_type,invoice_id,reg_id,guest_name,company_name,billing_address,tax_number,entry_date,
 debit,credit,method,reference,description,folio_total,guest_paid,created_by,created_at_utc,visit_id
FROM dbo.CompanyLedgerTB WHERE hotel_id=@hotel AND company_id=@company
ORDER BY entry_date,id;",companyId))
            {
                await using var rd=await cmd.ExecuteReaderAsync(ct);
                string Str(int i)=>Convert.ToString(rd[i])??"";
                while(await rd.ReadAsync(ct)) entries.Add(new(Str(0),Str(1),rd.IsDBNull(2)?null:Str(2),Str(3),Str(4),Str(5),Str(6),Str(7),
                    rd.GetDateTime(8),rd.GetDecimal(9),rd.GetDecimal(10),Str(11),Str(12),Str(13),
                    rd.IsDBNull(14)?null:rd.GetDecimal(14),rd.IsDBNull(15)?null:rd.GetDecimal(15),Council(s)?"":Str(16),rd.GetDateTime(17),Str(18)));
            }
            var bookings=await Bookings(cn,tx,s,companyId,selected.Name,ct);
            var posted=entries.Where(r=>r.Type=="Invoice").ToList();
            var logs=await CompanyLedgerPayments.LoadAsync(cn,tx,s.HotelId,
                bookings.Rows.Select(b=>b.RegId).Concat(posted.Select(i=>i.RegId)),ct);
            await tx.CommitAsync(ct);

            // Use existing payment logs once. Payments made before credit checkout
            // remain guest-folio receipts and do not reduce company debt again.
            var lookup=logs.ToLookup(x=>x.RegId,StringComparer.Ordinal);
            var warnings=new List<string>();
            var review=new HashSet<string>(StringComparer.Ordinal);
            foreach(var invoice in posted)
            {
                var allocation=CompanyLedgerPayments.Allocate(lookup[invoice.RegId].ToList(),
                    invoice.Date,invoice.GuestPaid,invoice.Reference);
                if(allocation.Warning!=null||!invoice.GuestPaid.HasValue) review.Add(invoice.Id);
                if(allocation.Warning!=null) warnings.Add("CI-"+invoice.Id+": "+allocation.Warning);
                foreach(var payment in allocation.Movements)
                {
                    entries.Add(new LedgerRow("PL-"+payment.Id,
                        payment.Amount>0?"Receipt":"PaymentRefund",invoice.Id,invoice.RegId,invoice.Guest,invoice.Company,
                        "","",payment.Date!.Value.Date,Math.Max(0,-payment.Amount),Math.Max(0,payment.Amount),
                        payment.Method,"",payment.Amount>0?"Payment received":"Payment refund",
                        null,null,"",invoice.CreatedUtc));
                }
            }
            // Do not expose the internal transfer watermark as a customer reference.
            entries=entries.Select(x=>x.Type=="Invoice"&&x.Reference.StartsWith("PaymentLogThrough:",StringComparison.Ordinal)
                ?x with { Reference="" }:x).OrderBy(x=>x.Date).ThenBy(x=>x.Type=="Invoice"?0:1)
                .ThenBy(x=>x.CreatedUtc).ThenBy(x=>x.Id,StringComparer.Ordinal).ToList();

            var opening=entries.Where(r=>r.Date<from.Date).Sum(r=>r.Debit-r.Credit);
            var period=entries.Where(r=>r.Date>=from.Date&&r.Date<=to.Date).ToArray();
            var debit=period.Sum(r=>r.Debit); var credit=period.Sum(r=>r.Credit);
            var allocated=entries.Where(r=>r.Type!="Invoice"&&r.InvoiceId!=null).GroupBy(r=>r.InvoiceId!)
                .ToDictionary(g=>g.Key,g=>g.Sum(x=>x.Credit-x.Debit));
            var invoices=entries.Where(r=>r.Type=="Invoice").Select(r=>new {
                invoice=r,received=allocated.GetValueOrDefault(r.Id),outstanding=r.Debit-allocated.GetValueOrDefault(r.Id),
                invoiceUrl=Url.Action("Index","BookingConfirmationInvoice",new {
                    reg_id=Encode(r.RegId),visit=Encode(r.VisitId),PG=Encode("CHECK-OUT")})
            }).Reverse().ToList();

            // One booking row per registration. Posted invoices retain their history even
            // if the operational master is missing or the company name is ambiguous.
            var invoiceMap=invoices.ToDictionary(i=>i.invoice.RegId,StringComparer.Ordinal);
            var liveBookings=bookings.Rows.Select(b=>{
                if(invoiceMap.TryGetValue(b.RegId,out var i))
                    return b with {Total=i.invoice.FolioTotal??b.Total,
                        GuestPaid=i.invoice.GuestPaid.HasValue?i.invoice.GuestPaid.Value+i.received:null,
                        GuestBalance=i.outstanding,InvoiceId=i.invoice.Id,InvoiceUrl=i.invoiceUrl,
                        NeedsReview=review.Contains(i.invoice.Id),VisitId=i.invoice.VisitId};
                var movements=lookup[b.RegId].ToList();
                var paid=movements.Count>0?movements.Sum(x=>x.Amount):b.GuestPaid;
                return b with {GuestPaid=paid,GuestBalance=b.Total.HasValue&&paid.HasValue?b.Total.Value-paid.Value:b.GuestBalance,
                    InvoiceUrl=BookingUrl(b)};
            }).ToList();
            var existing=liveBookings.Select(b=>b.RegId).ToHashSet(StringComparer.Ordinal);
            foreach(var i in invoices.Where(i=>!existing.Contains(i.invoice.RegId)))
                liveBookings.Add(new CompanyBooking(i.invoice.RegId,i.invoice.Guest,null,null,i.invoice.Date,"Checked out",
                    i.invoice.FolioTotal??(i.invoice.GuestPaid.HasValue?i.invoice.Debit+i.invoice.GuestPaid.Value:(decimal?)null),
                    i.invoice.GuestPaid.HasValue?i.invoice.GuestPaid.Value+i.received:(decimal?)null,i.outstanding,i.invoice.Id,
                    i.invoice.VisitId,i.invoiceUrl,review.Contains(i.invoice.Id),false));
            decimal running=opening;
            var statement=period.Select(r=>new{entry=r,balance=running+=r.Debit-r.Credit}).ToArray();
            return Json(new{success=true,opening,debit,credit,closing=opening+debit-credit,statement,bookings=liveBookings,bookingsWarning=bookings.Warning,
                reconciliationWarning=string.Join(" ",warnings)});
        }
        catch(SqlException ex)
        {
            _logger.LogWarning("Ledger read failed. SQL error {Error}.",ex.Number);
            return StatusCode(500,new{success=false,message="Unable to load the company ledger. Check the ledger database setup."});
        }
    }
    private string? BookingUrl(CompanyBooking b)
    {
        var status=new string((b.Status??"").Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
        var pg=status is "checkout" or "checkedout" or "departed" or "completed"?"CHECK-OUT":
            status is "checkin" or "checkedin" or "occupied" or "inhouse" or "stayover"?"CHECK-IN":"RESERVATION";
        return Url.Action("Index","BookingConfirmationInvoice",new{reg_id=Encode(b.RegId),visit=Encode(b.VisitId),PG=Encode(pg)});
    }

    private async Task<PaymentOptions> GetPaymentOptions(PmsMasterViewModel s,CancellationToken ct)
    {
        var currency="GBP";bool stripe=false,clover=false;
        await using(var cn=new SqlConnection(_connection))
        {
            await cn.OpenAsync(ct);
            await using(var q=new SqlCommand("SELECT TOP(1) currency FROM dbo.HotelsSignUpTB WHERE hotel_id=@hotel;",cn))
            {
                q.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=s.HotelId;
                var code=Convert.ToString(await q.ExecuteScalarAsync(ct))?.Trim().ToUpperInvariant();
                if(code?.Length==3)currency=code;
            }
            async Task<bool> Configured(string sql)
            {
                try{await using var q=new SqlCommand(sql,cn);q.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=s.HotelId;
                    return Convert.ToInt32(await q.ExecuteScalarAsync(ct))>0;}catch(SqlException){return false;}
            }
            stripe=await Configured("SELECT COUNT(*) FROM dbo.HotelStripeAccounts WHERE HotelId=@hotel AND ISNULL(AccessToken,'')<>'';");
            if(!Council(s))clover=await Configured("SELECT COUNT(*) FROM dbo.clovertb WHERE hotel_id=@hotel AND ISNULL(access_token,'')<>'';");
        }
        if(Council(s))return new(false,stripe,false,currency);
        var scope=await FrontDeskCalendarActionScope.LoadAsync(_connection,s.HotelId,s.UserId,ct);
        var record=scope.Allows("RecordPayment");
        return new(record&&scope.Allows("ManualPayment"),
            record&&stripe&&new[]{"vcPayment","ChargeVC","VirtualCard","VC_PAYMENT","CardPayment","card_payment"}.Any(scope.Allows),
            record&&(stripe||clover)&&new[]{"pdqPayment","PDQ_PAYMENT","PDQPayment","pdq_payment"}.Any(scope.Allows),currency);
    }

    [HttpGet("PaymentContext")]
    public async Task<IActionResult> PaymentContext(string expectedHotelId,long companyId,string regId,CancellationToken ct)
    {
        var s=await _master.GetOrBuildAsync(HttpContext,ct);
        if(!CanAccess(s)||!ScopeMatch(s,expectedHotelId))return LedgerDataDenied("Payment access is unavailable.");
        var options=await GetPaymentOptions(s,ct);
        if(!options.Manual&&!options.Online&&!options.Pdq)return LedgerDataDenied("No payment method is permitted.");
        var context=await CompanyLedgerPaymentAccess.ResolveAsync(_connection,s.HotelId,s.UserId,companyId,regId,Council(s),ct);
        if(context==null)return BadRequest(new{success=false,message="No payable balance was found, or this booking requires review."});
        return Json(new{success=true,context,options,userId=s.UserId});
    }

    [HttpPost("RecordPayment"),ValidateAntiForgeryToken]
    public async Task<IActionResult> RecordPayment(string expectedHotelId,long companyId,[FromBody] RecordCheckInPaymentRequest input,
        [FromServices] IConfiguration configuration,
        [FromServices] IHttpClientFactory httpClientFactory,
        [FromServices] IAvailabilityAutoUpdateQueue availabilityQueue,
        [FromServices] ILoggerFactory loggerFactory,
        CancellationToken ct)
    {
        try
        {
            var s=await _master.GetOrBuildAsync(HttpContext,ct);
            if(!CanAccess(s)||!ScopeMatch(s,expectedHotelId)||Council(s)||!(await GetPaymentOptions(s,ct)).Manual)
                return StatusCode(403,new{ok=false,message="Manual payment permission is required."});
            if(input==null||!ModelState.IsValid||input.Amount<=0||decimal.Round(input.Amount,2)!=input.Amount||
                string.IsNullOrWhiteSpace(input.Method)||CorporateLedgerSql.IsCompanyCredit(input.Method)||
                input.Method.Trim().Equals("Complementary",StringComparison.OrdinalIgnoreCase))
                return BadRequest(new{ok=false,message="Select a real payment method and positive amount."});
            var context=await CompanyLedgerPaymentAccess.ResolveAsync(_connection,s.HotelId,s.UserId,companyId,input.RegId,false,ct);
            if(context==null||input.Amount>context.Balance)
                return BadRequest(new{ok=false,message="The booking is not payable or the balance has changed."});

            // ICheckInService is not registered in Program.cs. Construct it from
            // the registered dependencies just as CheckInController and
            // FrontDeskCalendarController do, after permission/balance checks.
            var checkIn=new CheckInService(configuration,_clock,httpClientFactory,availabilityQueue,
                loggerFactory.CreateLogger<CheckInService>());

            // Share the existing Check-In payment service and its transaction/audit rules.
            // Never accept client-submitted gateway IDs, status or room-security changes.
            var result=await checkIn.RecordPaymentAsync(s.HotelId,s.UserId,s.UserName,
                HttpContext.Connection.RemoteIpAddress?.ToString()??"",
                new RecordCheckInPaymentRequest{RegId=context.RegId,VisitId=context.VisitId,Amount=input.Amount,
                    Method=input.Method,Note=input.Note},ct);
            return Json(new{ok=result.Success,message=result.Message,regId=result.RegId,id=result.Id,data=result.Data});
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested)
        {
            throw;
        }
        catch(Exception ex)
        {
            // Keep unexpected server/SQL details in the server log, not the browser.
            _logger.LogError(ex,"Company ledger manual payment failed. Trace ID: {TraceId}",HttpContext.TraceIdentifier);
            return StatusCode(500,new{ok=false,message="Unable to confirm the payment. Check the booking payment history before trying again.",
                traceId=HttpContext.TraceIdentifier});
        }
    }

    public sealed record OnlineRequest(string RegId,decimal Amount,string PaymentMode);
    [HttpPost("OnlineLink"),ValidateAntiForgeryToken]
    public async Task<IActionResult> OnlineLink(string expectedHotelId,long companyId,[FromBody] OnlineRequest input,
        [FromServices] IDataProtectionProvider protection,CancellationToken ct)
    {
        var s=await _master.GetOrBuildAsync(HttpContext,ct);
        if(!CanAccess(s)||!ScopeMatch(s,expectedHotelId)||!(await GetPaymentOptions(s,ct)).Online)
            return StatusCode(403,new{ok=false,message="Online payment is not permitted."});
        if(input==null||!ModelState.IsValid||input.PaymentMode!="charge"||input.Amount<=0||decimal.Round(input.Amount,2)!=input.Amount)
            return BadRequest(new{ok=false,message="Choose a valid card charge amount."});
        var context=await CompanyLedgerPaymentAccess.ResolveAsync(_connection,s.HotelId,s.UserId,companyId,input.RegId,Council(s),ct);
        if(context==null||input.Amount>context.Balance)
            return BadRequest(new{ok=false,message="The balance changed or the booking is not available for payment. Refresh the ledger."});
        static string B64(string v)=>Uri.EscapeDataString(WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(v)));
        var id=Guid.NewGuid().ToString("N");
        var expiration=DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds();
        var payload=$"reg_id={B64(context.RegId)}&hotel_id={B64(s.HotelId)}&name={B64(context.GuestName)}"+
            $"&amount={B64(input.Amount.ToString(CultureInfo.InvariantCulture))}&arrival={B64(context.Arrival?.ToString("yyyy-MM-dd")??"")}"+
            $"&depart={B64(context.Departure?.ToString("yyyy-MM-dd")??"")}&src={B64(context.Source)}&userid={B64(s.UserId)}"+
            $"&payment_mode=charge&ledger_company={companyId.ToString(CultureInfo.InvariantCulture)}&ledger_council={(Council(s)?1:0)}"+
            $"&ledger_exp={expiration}&ledger_nonce={id}";
        var token=protection.CreateProtector("ORAPMS.PayNowShare.v1").Protect(payload);
        // Same-origin protected link: the existing PayNow controller creates Stripe Checkout.
        var url=Url.Action("Secure","PayNow",new{t=token});
        return Json(new{ok=true,data=new{paymentUrl=url,paymentMode="charge"}});
    }

    private static string Encode(string value)=>Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
}
