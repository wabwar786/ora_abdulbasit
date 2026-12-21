using System.Data;
using Microsoft.Data.SqlClient;

namespace Orapmshms.Services;

// All company identity and credit decisions are made against the current hotel and saved reservation.
internal static class CorporateLedgerSql
{
    internal sealed record Company(long Id, string Name, string Address, string TaxNumber, bool Active, bool Credit, DateTime? ContractStart, DateTime? ContractEnd)
    {
        internal bool CreditAllowedOn(DateTime hotelDate) =>
            Active && Credit && ContractStart.HasValue && ContractEnd.HasValue &&
            ContractStart.Value.Date <= hotelDate.Date && hotelDate.Date <= ContractEnd.Value.Date;
        internal string CreditBlockReason(DateTime hotelDate) =>
            !Active || !Credit ? "" :
            !ContractStart.HasValue || !ContractEnd.HasValue ? "Complete the company contract dates before using credit." :
            !CreditAllowedOn(hotelDate) ? "The hotel date is outside the company contract period." : "";
    }
    internal static bool IsCompanyCredit(string? value) =>
        new[] { "credit", "bill to company", "credit / bill to company", "credit/bill to company" }
            .Contains((value ?? "").Trim(), StringComparer.OrdinalIgnoreCase);
    private static SqlCommand Query(SqlConnection cn, SqlTransaction? tx, string sql, string hotel, string reg)
    {
        var cmd = new SqlCommand(sql,cn,tx);
        cmd.Parameters.Add("@hotel",SqlDbType.VarChar,50).Value=hotel;
        cmd.Parameters.Add("@reg",SqlDbType.VarChar,50).Value=reg;
        return cmd;
    }

    internal static async Task<string> SavedCompanyAsync(SqlConnection cn, SqlTransaction? tx,
        string hotel,string reg,CancellationToken ct)
    {
        // Follow the existing check-in resolver for old records with reversed Status/Agency.
        await using var cmd=Query(cn,tx,@"
WITH saved AS (
 SELECT TOP(1) Status, Agency FROM dbo.GuestInformationLogTB
 WHERE hotel_id=@hotel AND reg_id=@reg ORDER BY id DESC
), reserved AS (
 SELECT TOP(1) Status, Agency FROM dbo.NewReservationsTB
 WHERE hotel_id=@hotel AND reg_id=@reg ORDER BY id DESC
), s AS (
 SELECT Status,Agency FROM saved
 UNION ALL SELECT Status,Agency FROM reserved WHERE NOT EXISTS(SELECT 1 FROM saved)
)
SELECT TOP(1) CASE WHEN EXISTS(SELECT 1 FROM dbo.SourceTB x WHERE x.hotel_id=@hotel AND x.source=s.Status)
 AND NOT EXISTS(SELECT 1 FROM dbo.SourceTB x WHERE x.hotel_id=@hotel AND x.source=s.Agency)
 AND (EXISTS(SELECT 1 FROM dbo.CompaniesTB x WHERE x.hotel_id=@hotel AND x.company=s.Agency)
 OR NULLIF(LTRIM(RTRIM(ISNULL(s.Agency,''))),'') IS NULL)
 THEN s.Agency ELSE s.Status END FROM s;",hotel,reg);
        return Convert.ToString(await cmd.ExecuteScalarAsync(ct))?.Trim() ?? "";
    }

    internal static async Task<Company?> FindCompanyAsync(SqlConnection cn,SqlTransaction? tx,
        string hotel,string name,CancellationToken ct)
    {
        if(string.IsNullOrWhiteSpace(name)) return null;
        await using var cmd=Query(cn,tx,@"
SELECT TOP(2) id, company, ISNULL(address,''), ISNULL(vat_no,''), ISNULL(is_active,1), ISNULL(allow_credit,0), contract_start_date, contract_end_date
FROM dbo.CompaniesTB WHERE hotel_id=@hotel AND LTRIM(RTRIM(company))=@name ORDER BY id;",hotel,"");
        cmd.Parameters.Add("@name",SqlDbType.NVarChar,250).Value=name.Trim();
        await using var rd=await cmd.ExecuteReaderAsync(ct);
        if(!await rd.ReadAsync(ct)) return null;
        var company=new Company(Convert.ToInt64(rd[0]),Convert.ToString(rd[1])??"",Convert.ToString(rd[2])??"",
            Convert.ToString(rd[3])??"",Convert.ToBoolean(rd[4]),Convert.ToBoolean(rd[5]),rd.IsDBNull(6)?null:rd.GetDateTime(6),rd.IsDBNull(7)?null:rd.GetDateTime(7));
        // Name-based legacy reservation links must not silently choose an ambiguous company.
        return await rd.ReadAsync(ct) ? null : company;
    }

    internal static async Task<bool> ValidSelectionAsync(SqlConnection cn,SqlTransaction tx,string hotel,string reg,string? name,CancellationToken ct)
    {
        if(string.IsNullOrWhiteSpace(name)) return true;
        var company=await FindCompanyAsync(cn,tx,hotel,name,ct);
        if(company?.Active==true) return true;
        // An existing historical association may remain untouched after deactivation.
        return !string.IsNullOrEmpty(reg) && string.Equals(await SavedCompanyAsync(cn,tx,hotel,reg,ct),name.Trim(),StringComparison.OrdinalIgnoreCase);
    }

    internal static async Task<decimal> TransferredAsync(SqlConnection cn,SqlTransaction? tx,string hotel,string reg,CancellationToken ct)
    {
        if(string.IsNullOrWhiteSpace(reg)) return 0;
        await using var cmd=Query(cn,tx,@"SELECT ISNULL(SUM(debit),0) FROM dbo.CompanyLedgerTB WITH(HOLDLOCK) WHERE hotel_id=@hotel AND reg_id=@reg AND entry_type='Invoice';",hotel,reg);
        return Convert.ToDecimal(await cmd.ExecuteScalarAsync(ct));
    }

    internal static async Task<long> TransferAsync(SqlConnection cn,SqlTransaction tx,string hotel,string reg,
        string visit,string guest,decimal amount,decimal total,decimal paid,DateTime date,string user,CancellationToken ct)
    {
        // Check again in the shared service: the Calendar endpoint also calls checkout.
        await using(var role=Query(cn,tx,@"SELECT TOP(1) 1 FROM dbo.Hms_accounts
WHERE CONVERT(nvarchar(100),user_id)=@user AND LOWER(LTRIM(RTRIM(role)))='council';",hotel,reg))
        {
            role.Parameters.Add("@user",SqlDbType.NVarChar,150).Value=user;
            if(await role.ExecuteScalarAsync(ct)!=null)
                throw new InvalidOperationException("Only hotel staff can transfer a guest balance to a company ledger.");
        }
        var name=await SavedCompanyAsync(cn,tx,hotel,reg,ct);
        var company=await FindCompanyAsync(cn,tx,hotel,name,ct);
        if(company is null || !company.Active || !company.Credit)
            throw new InvalidOperationException("The saved reservation company is not active or is not allowed credit.");
        if(!company.CreditAllowedOn(date))
            throw new InvalidOperationException(company.CreditBlockReason(date));
        // Prefer values from the same latest snapshot that supplied checkoutRemaining.
        await using(var snapshot=Query(cn,tx,@"SELECT TOP(1) TRY_CONVERT(decimal(18,2),grand_total),
 TRY_CONVERT(decimal(18,2),paid_amount) FROM dbo.PaymentsUpdateTB
 WHERE hotel_id=@hotel AND reg_id=@reg ORDER BY id DESC;",hotel,reg))
        {
            await using var rd=await snapshot.ExecuteReaderAsync(ct);
            if(await rd.ReadAsync(ct)) {
                if(!rd.IsDBNull(0)) total=rd.GetDecimal(0);
                if(!rd.IsDBNull(1)) paid=rd.GetDecimal(1);
            }
        }
        if(amount<=0 || await TransferredAsync(cn,tx,hotel,reg,ct)>0)
            throw new InvalidOperationException("The company balance has already been transferred or there is no balance to transfer.");
        await using var cmd=Query(cn,tx,@"
INSERT dbo.CompanyLedgerTB(hotel_id,company_id,entry_type,reg_id,visit_id,guest_name,company_name,billing_address,tax_number,
entry_date,debit,credit,method,reference,description,folio_total,guest_paid,created_by)
OUTPUT INSERTED.id
VALUES(@hotel,@company,'Invoice',@reg,@visit,@guest,@name,@address,@tax,@date,@amount,0,'Bill to Company',@reference,
'Unpaid guest folio transferred at final checkout',@total,@paid,@user);",hotel,reg);
        cmd.Parameters.Add("@company",SqlDbType.BigInt).Value=company.Id;
        cmd.Parameters.Add("@reference",SqlDbType.NVarChar,150).Value=CompanyLedgerPayments.Watermark(
            await CompanyLedgerPayments.LastIdAsync(cn,tx,hotel,reg,ct));
        cmd.Parameters.Add("@visit",SqlDbType.VarChar,50).Value=visit;
        cmd.Parameters.Add("@guest",SqlDbType.NVarChar,250).Value=guest;
        cmd.Parameters.Add("@name",SqlDbType.NVarChar,250).Value=company.Name;
        cmd.Parameters.Add("@address",SqlDbType.NVarChar,500).Value=company.Address;
        cmd.Parameters.Add("@tax",SqlDbType.NVarChar,100).Value=company.TaxNumber;
        cmd.Parameters.Add("@date",SqlDbType.Date).Value=date.Date;
        Money(cmd,"@amount",amount); Money(cmd,"@total",total); Money(cmd,"@paid",paid);
        cmd.Parameters.Add("@user",SqlDbType.NVarChar,150).Value=user;
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
    }
    internal static void Money(SqlCommand cmd,string key,decimal value)
    { var p=cmd.Parameters.Add(key,SqlDbType.Decimal);p.Precision=18;p.Scale=2;p.Value=value; }
}
