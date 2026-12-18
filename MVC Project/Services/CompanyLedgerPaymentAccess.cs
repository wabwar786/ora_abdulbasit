using System.Data;
using Microsoft.Data.SqlClient;

namespace Orapmshms.Services;

// The company ledger never trusts a browser's company, guest, balance or source.
// Both link creation and protected link redemption use this same live lookup.
internal static class CompanyLedgerPaymentAccess
{
    internal sealed record Context(string RegId,string GuestName,string VisitId,string Source,
        DateTime? Arrival,DateTime? Departure,decimal Balance,string Status);

    internal static async Task<Context?> ResolveAsync(string connection,string hotel,string user,long company,
        string reg,bool council,CancellationToken ct)
    {
        if(company<=0||string.IsNullOrWhiteSpace(hotel)||string.IsNullOrWhiteSpace(user)||string.IsNullOrWhiteSpace(reg)||reg.Length>100)return null;
        await using var cn=new SqlConnection(connection);await cn.OpenAsync(ct);
        await using var tx=(SqlTransaction)await cn.BeginTransactionAsync(IsolationLevel.Serializable,ct);
        SqlCommand Cmd(string sql)
        {
            var c=new SqlCommand(sql,cn,tx);
            c.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotel;
            c.Parameters.Add("@user",SqlDbType.NVarChar,150).Value=user;
            c.Parameters.Add("@company",SqlDbType.BigInt).Value=company;
            c.Parameters.Add("@reg",SqlDbType.VarChar,100).Value=reg;
            c.Parameters.Add("@council",SqlDbType.Bit).Value=council;
            return c;
        }
        await using(var q=Cmd(@"
SELECT COUNT_BIG(*) FROM dbo.CompaniesTB c WHERE c.id=@company AND c.hotel_id=@hotel
AND (@council=0 OR (ISNULL(c.is_active,1)=1 AND c.account_user_id=@user
 AND (SELECT COUNT_BIG(*) FROM dbo.CompaniesTB WHERE account_user_id=@user)=1));"))
            if(Convert.ToInt64(await q.ExecuteScalarAsync(ct))!=1)return null;
        long? invoiceCompany=null;
        await using(var q=Cmd("SELECT company_id FROM dbo.CompanyLedgerTB WHERE hotel_id=@hotel AND reg_id=@reg AND entry_type='Invoice';"))
        {
            var v=await q.ExecuteScalarAsync(ct);
            if(v!=null&&v!=DBNull.Value)invoiceCompany=Convert.ToInt64(v);
        }
        if(invoiceCompany.HasValue&&invoiceCompany.Value!=company)return null;
        if(!invoiceCompany.HasValue)
        {
            var name=await CorporateLedgerSql.SavedCompanyAsync(cn,tx,hotel,reg,ct);
            var selected=await CorporateLedgerSql.FindCompanyAsync(cn,tx,hotel,name,ct);
            if(selected?.Id!=company)return null;
        }
        string guest,visit,source,status;DateTime? arrival,departure;decimal? due;
        await using(var q=Cmd(@"
;WITH G AS (SELECT TOP(1) GuestName,LastName,visit_id,ArrivalDate,DepartureDate,res_status
 FROM dbo.GuestInformationLogTB WHERE hotel_id=@hotel AND reg_id=@reg ORDER BY id DESC),
N AS (SELECT TOP(1) GuestName,LastName,ArrivalDate,dept_date,res_status
 FROM dbo.NewReservationsTB WHERE hotel_id=@hotel AND reg_id=@reg ORDER BY id DESC),
M AS (
 SELECT GuestName,LastName,CONVERT(varchar(100),visit_id) visit_id,
  CONVERT(varchar(50),ArrivalDate,23) arrival,CONVERT(varchar(50),DepartureDate,23) departure,res_status,'GI' src FROM G
 UNION ALL
 SELECT GuestName,LastName,'',CONVERT(varchar(50),ArrivalDate,23),CONVERT(varchar(50),dept_date,23),res_status,'NR'
 FROM N WHERE NOT EXISTS(SELECT 1 FROM G))
SELECT LTRIM(RTRIM(CONCAT(m.GuestName,' ',m.LastName))),ISNULL(m.visit_id,''),m.src,ISNULL(m.res_status,''),
 COALESCE(TRY_CONVERT(date,m.arrival,23),TRY_CONVERT(date,m.arrival,110),TRY_CONVERT(date,m.arrival,103)),
 COALESCE(TRY_CONVERT(date,m.departure,23),TRY_CONVERT(date,m.departure,110),TRY_CONVERT(date,m.departure,103)),
 p.remaining
FROM M m
OUTER APPLY(SELECT TOP(1) TRY_CONVERT(decimal(18,2),remaining_amount) remaining
 FROM dbo.PaymentsUpdateTB WHERE hotel_id=@hotel AND reg_id=@reg ORDER BY id DESC) p
WHERE LOWER(REPLACE(REPLACE(LTRIM(RTRIM(ISNULL(m.res_status,''))),'-',''),' ','')) NOT IN ('cancelled','canceled','cancel','noshow')
 AND NOT EXISTS(SELECT 1 FROM dbo.CancelledReservationsTB WHERE hotel_id=@hotel AND reg_id=@reg)
 AND NOT EXISTS(SELECT 1 FROM dbo.NoShowTB WHERE hotel_id=@hotel AND reg_id=@reg)
 AND EXISTS(SELECT 1 FROM dbo.payments WHERE hotel_id=@hotel AND reg_id=@reg);"))
        {
            await using var r=await q.ExecuteReaderAsync(ct);
            if(!await r.ReadAsync(ct))return null;
            guest=Convert.ToString(r[0])??"";visit=Convert.ToString(r[1])??"";source=Convert.ToString(r[2])??"NR";status=Convert.ToString(r[3])??"";
            arrival=r.IsDBNull(4)?null:r.GetDateTime(4);departure=r.IsDBNull(5)?null:r.GetDateTime(5);
            due=r.IsDBNull(6)?null:r.GetDecimal(6);
        }
        if(invoiceCompany.HasValue)
        {
            var debt=await CompanyLedgerPayments.DebtAsync(cn,tx,hotel,reg,ct);
            if(debt==null||debt.NeedsPaymentReview)return null;
            due=debt.Outstanding;
        }
        if(!due.HasValue||due.Value<=0.005m)return null;
        await tx.CommitAsync(ct);
        return new Context(reg,guest,visit,source,arrival,departure,due.Value,status);
    }
}
