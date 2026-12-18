using System.Data;
using Microsoft.Data.SqlClient;

namespace Orapmshms.Services;

// A view of money actually recorded by the existing reservation payment paths.
// No payment copies, triggers, gateway calls or writes are made here.
internal static class CompanyLedgerPayments
{
    internal sealed record Movement(long Id,string RegId,DateTime? Date,decimal Amount,string Method);
    internal sealed record Allocation(IReadOnlyList<Movement> Movements,string? Warning)
    {
        internal decimal Net => Movements.Sum(x=>x.Amount);
    }

    internal static async Task<List<Movement>> LoadAsync(SqlConnection cn,SqlTransaction? tx,
        string hotel,IEnumerable<string> registrations,CancellationToken ct)
    {
        var result=new List<Movement>();
        foreach(var batch in registrations.Where(x=>!string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal).Chunk(400))
        {
            var keys=batch.Select((_,i)=>"@r"+i).ToArray();
            await using var cmd=new SqlCommand(@"
SELECT id,CONVERT(varchar(100),reg_id),
  COALESCE(TRY_CONVERT(date,currentdate,23),TRY_CONVERT(date,currentdate,110),TRY_CONVERT(date,currentdate,103),TRY_CONVERT(date,currentdate)),
  TRY_CONVERT(decimal(18,2),paid_amount),ISNULL(payment_method,'')
FROM dbo.PaymentsLogTB
WHERE hotel_id=@hotel AND reg_id IN ("+string.Join(",",keys)+@")
  AND TRY_CONVERT(decimal(18,2),paid_amount)<>0
  AND ISNULL(name,'')<>'Security Deduction'
  AND LOWER(LTRIM(RTRIM(ISNULL(payment_method,'')))) NOT IN ('credit','bill to company','credit / bill to company','credit/bill to company')
ORDER BY id;",cn,tx);
            cmd.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotel;
            for(int i=0;i<batch.Length;i++) cmd.Parameters.Add(keys[i],SqlDbType.VarChar,100).Value=batch[i];
            await using var rd=await cmd.ExecuteReaderAsync(ct);
            while(await rd.ReadAsync(ct))
                result.Add(new(Convert.ToInt64(rd[0]),Convert.ToString(rd[1])??"",rd.IsDBNull(2)?null:rd.GetDateTime(2),
                    rd.GetDecimal(3),Convert.ToString(rd[4])??""));
        }
        return result;
    }

    internal static string Watermark(long id)=>"PaymentLogThrough:"+id.ToString(System.Globalization.CultureInfo.InvariantCulture);
    internal static async Task<long> LastIdAsync(SqlConnection cn,SqlTransaction tx,string hotel,string reg,CancellationToken ct)
    {
        await using var cmd=new SqlCommand("SELECT ISNULL(MAX(CONVERT(bigint,id)),0) FROM dbo.PaymentsLogTB WHERE hotel_id=@hotel AND reg_id=@reg;",cn,tx);
        cmd.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotel;
        cmd.Parameters.Add("@reg",SqlDbType.VarChar,100).Value=reg;
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
    }

    internal static Allocation Allocate(IReadOnlyList<Movement> input,DateTime invoiceDate,decimal? paidAtTransfer,string reference)
    {
        var logs=input.OrderBy(x=>x.Id).ToList();
        long cutoff;
        const string prefix="PaymentLogThrough:";
        if(reference.StartsWith(prefix,StringComparison.Ordinal)&&long.TryParse(reference[prefix.Length..],out var anchor)&&anchor>=0)
            cutoff=anchor;
        else
        {
            // Legacy invoice: infer the transfer boundary only when an exact recorded
            // cumulative paid amount matches the saved pre-transfer amount. Do not
            // pretend a payment made before transfer was a company receipt.
            if(!paidAtTransfer.HasValue) return new(Array.Empty<Movement>(),"Missing pre-transfer payment amount; review this invoice.");
            if(logs.Any(x=>x.Date==null)) return new(Array.Empty<Movement>(),"A payment has no valid date; review this invoice.");
            decimal running=0m;
            var candidates=new List<long>();
            var lastEarlier=logs.Where(x=>x.Date!.Value.Date<invoiceDate.Date).Select(x=>x.Id).DefaultIfEmpty(0).Max();
            if(paidAtTransfer.Value==0m&&lastEarlier==0) candidates.Add(0);
            foreach(var log in logs)
            {
                running+=log.Amount;
                if(log.Date!.Value.Date<=invoiceDate.Date&&log.Id>=lastEarlier&&running==paidAtTransfer.Value)
                    candidates.Add(log.Id);
            }
            if(candidates.Count==0)
                return new(Array.Empty<Movement>(),"Historic payment log does not reconcile to the saved transfer amount; review this invoice.");
            cutoff=candidates.Max();
        }
        var subsequent=logs.Where(x=>x.Id>cutoff).ToList();
        if(subsequent.Any(x=>!x.Date.HasValue))
            return new(subsequent.Where(x=>x.Date.HasValue).ToList(),"An undated payment requires review before company settlement.");
        // For a backdated posting, the company cannot have a debt before transfer.
        // Use the transfer date for the company statement only.
        return new(subsequent.Select(x=>x with {Date=x.Date!.Value.Date<invoiceDate.Date?invoiceDate.Date:x.Date}).ToList(),null);
    }

    internal sealed record Debt(decimal Transferred,decimal Outstanding,string? Warning,decimal? GuestPaid,decimal LegacyReceipts)
    {
        // GuestPaid retains its previous meaning for CheckInService. Legacy company
        // receipts are additional money received, not a second guest payment.
        internal decimal? TotalReceived => GuestPaid.HasValue ? GuestPaid.Value+LegacyReceipts : null;
        internal bool NeedsPaymentReview => Warning!=null || !TotalReceived.HasValue;
        internal string CalendarPaymentStatus => NeedsPaymentReview ? "Payment Review Required" :
            Outstanding<=0.005m ? "Fully Paid" : TotalReceived.GetValueOrDefault()>0.005m ? "Partially Paid" : "Not Paid";
    }

    internal static Debt BuildDebt(decimal debit,decimal? paid,DateTime date,string reference,decimal legacy,
        IReadOnlyList<Movement> logs)
    {
        var allocation=Allocate(logs,date,paid,reference);
        return new(debit,debit-legacy-allocation.Net,allocation.Warning,paid.HasValue?paid.Value+allocation.Net:null,legacy);
    }

    // Read invoice balances in batches for the whole visible calendar. One
    // invoice per hotel/registration is enforced by the existing unique index.
    // No payment write, no change to the guest folio and no per-room query.
    internal static async Task<Dictionary<string,Debt>> DebtsAsync(SqlConnection cn,string hotel,
        IEnumerable<string> registrations,CancellationToken ct)
    {
        var result=new Dictionary<string,Debt>(StringComparer.OrdinalIgnoreCase);
        var ids=registrations.Where(x=>!string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if(ids.Length==0)return result;
        // Older properties/databases without the optional corporate module can
        // still load their normal calendar.
        await using(var schema=new SqlCommand("SELECT OBJECT_ID('dbo.CompanyLedgerTB','U');",cn))
        {
            var table=await schema.ExecuteScalarAsync(ct);
            if(table==null || table==DBNull.Value)return result;
        }
        var invoices=new List<(string Reg,decimal Debit,decimal? Paid,DateTime Date,string Reference,decimal Legacy)>();
        foreach(var batch in ids.Chunk(400))
        {
            var keys=batch.Select((_,i)=>"@r"+i).ToArray();
            await using var cmd=new SqlCommand(@"
SELECT CONVERT(varchar(100),i.reg_id),i.debit,i.guest_paid,i.entry_date,ISNULL(i.reference,''),
       ISNULL((SELECT SUM(r.credit-r.debit) FROM dbo.CompanyLedgerTB r
        WHERE r.hotel_id=i.hotel_id AND r.company_id=i.company_id AND r.invoice_id=i.id AND r.entry_type='Receipt'),0)
FROM dbo.CompanyLedgerTB i
WHERE i.hotel_id=@hotel AND i.entry_type='Invoice' AND i.reg_id IN ("+string.Join(",",keys)+");",cn);
            cmd.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotel;
            for(int i=0;i<batch.Length;i++)cmd.Parameters.Add(keys[i],SqlDbType.VarChar,100).Value=batch[i];
            await using var rd=await cmd.ExecuteReaderAsync(ct);
            while(await rd.ReadAsync(ct))
                invoices.Add((rd.GetString(0).Trim(),rd.GetDecimal(1),rd.IsDBNull(2)?null:rd.GetDecimal(2),
                    rd.GetDateTime(3),Convert.ToString(rd[4])??"",Convert.ToDecimal(rd[5])));
        }
        var logs=await LoadAsync(cn,null,hotel,invoices.Select(i=>i.Reg),ct);
        var lookup=logs.ToLookup(x=>x.RegId.Trim(),StringComparer.OrdinalIgnoreCase);
        foreach(var invoice in invoices)
            result[invoice.Reg]=BuildDebt(invoice.Debit,invoice.Paid,invoice.Date,invoice.Reference,invoice.Legacy,
                lookup[invoice.Reg].ToList());
        return result;
    }
    internal static async Task<Debt?> DebtAsync(SqlConnection cn,SqlTransaction? tx,string hotel,string reg,CancellationToken ct,bool forUpdate=false)
    {
        await using var cmd=new SqlCommand(@"
SELECT i.debit,i.guest_paid,i.entry_date,ISNULL(i.reference,''),
       ISNULL((SELECT SUM(r.credit-r.debit) FROM dbo.CompanyLedgerTB r
        WHERE r.hotel_id=i.hotel_id AND r.company_id=i.company_id AND r.invoice_id=i.id AND r.entry_type='Receipt'),0)
FROM dbo.CompanyLedgerTB i "+(forUpdate?"WITH(UPDLOCK,HOLDLOCK)":"")+@" WHERE i.hotel_id=@hotel AND i.reg_id=@reg AND i.entry_type='Invoice';",cn,tx);
        cmd.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotel;
        cmd.Parameters.Add("@reg",SqlDbType.VarChar,100).Value=reg;
        decimal debit,legacy;decimal? paid;DateTime date;string reference;
        await using(var rd=await cmd.ExecuteReaderAsync(ct))
        {
            if(!await rd.ReadAsync(ct))return null;
            debit=rd.GetDecimal(0);paid=rd.IsDBNull(1)?null:rd.GetDecimal(1);date=rd.GetDateTime(2);
            reference=Convert.ToString(rd[3])??"";legacy=Convert.ToDecimal(rd[4]);
        }
        var logs=await LoadAsync(cn,tx,hotel,new[]{reg},ct);
        return BuildDebt(debit,paid,date,reference,legacy,logs);
    }
}
