using System.Data;
using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;
using Orapmshms.Models;

namespace Orapmshms.Services;

public sealed class CompanyAccountsService
{
    private readonly string _connectionString;
    public CompanyAccountsService(IConfiguration configuration) =>
        _connectionString = configuration.GetConnectionString("con")
            ?? throw new InvalidOperationException("ConnectionStrings:con is missing.");

    public async Task<List<CompanyAccountRow>> ListAsync(string hotel, CancellationToken ct)
    {
        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        return await ReadRowsAsync(cn,null,hotel,null,ct);
    }

    public async Task<CompanyAccountRow?> GetAsync(string hotel,long id,CancellationToken ct)
    {
        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        return (await ReadRowsAsync(cn,null,hotel,id,ct)).SingleOrDefault();
    }

    private static async Task<List<CompanyAccountRow>> ReadRowsAsync(SqlConnection cn,SqlTransaction? tx,
        string hotel,long? id,CancellationToken ct)
    {
        await using var cmd = new SqlCommand(@"
SELECT c.id,c.company,c.contactperson,c.email,c.phoneno,c.address,c.country,
       c.registration_no,c.vat_no,ISNULL(c.is_active,1),ISNULL(c.allow_credit,0),
       c.account_user_id,a.fullname,a.username,a.email,c.contract_start_date,c.contract_end_date,c.tax_included_in_rate
FROM dbo.CompaniesTB c
OUTER APPLY (
    SELECT TOP (1) fullname,username,email
    FROM dbo.Hms_accounts
    WHERE CONVERT(nvarchar(100),user_id)=c.account_user_id
      AND hotel_id=c.hotel_id
      AND role='Council'
    ORDER BY hid DESC
) a
WHERE c.hotel_id=@hotel AND (@id IS NULL OR c.id=@id) ORDER BY c.company,c.id DESC;", cn,tx);
        Add(cmd,"@hotel",hotel,100);
        cmd.Parameters.Add("@id",SqlDbType.BigInt).Value=id.HasValue?(object)id.Value:DBNull.Value;
        var result = new List<CompanyAccountRow>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while(await r.ReadAsync(ct))
            result.Add(new(Convert.ToInt64(r.GetValue(0)),Text(r,1),Text(r,2),Text(r,3),
                Text(r,4),Text(r,5),Text(r,6),Text(r,7),Text(r,8),
                Convert.ToBoolean(r.GetValue(9)),Convert.ToBoolean(r.GetValue(10)),
                Text(r,11),Text(r,12),Text(r,13),Text(r,14),r.IsDBNull(15)?null:r.GetDateTime(15),r.IsDBNull(16)?null:r.GetDateTime(16),r.IsDBNull(17)?null:Convert.ToBoolean(r[17])));
        return result;
    }

    // Company record, optional linked login and default-page row either all commit or all roll back.
    public async Task<CompanyAccountRow> SaveAsync(string hotel, string actor, string ip, CompanyAccountInput input, CancellationToken ct)
    {
        var name = Clean(input.Company);
        if (name.Length == 0 || name == "--Select--")
            throw new CompanyAccountValidationException("Enter a company name.");
        if (input.AllowCredit && (!input.ContractStartDate.HasValue || !input.ContractEndDate.HasValue))
            throw new CompanyAccountValidationException("Enter both contract dates before enabling credit.");
        if (input.ContractStartDate.HasValue && input.ContractEndDate.HasValue &&
            input.ContractStartDate.Value.Date > input.ContractEndDate.Value.Date)
            throw new CompanyAccountValidationException("Contract end date cannot be before the start date.");
        if (input.CreateLogin && (Clean(input.FullName).Length == 0 ||
            Clean(input.Username).Length == 0 || Clean(input.LoginEmail).Length == 0 ||
            string.IsNullOrWhiteSpace(input.Password) || input.Password.Length < 8 ||
            input.Password.Length > 100 || input.Password != input.ConfirmPassword))
            throw new CompanyAccountValidationException("Complete all user account fields, enter a matching password of at least 8 characters, in the login fields.");

        await using var cn = new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await cn.BeginTransactionAsync(IsolationLevel.Serializable,ct);
        try
        {
            string existingUser = "";
            if (input.Id.HasValue)
            {
                await using var find = new SqlCommand(@"
SELECT company,account_user_id,ISNULL(is_active,1) FROM dbo.CompaniesTB WITH(UPDLOCK,HOLDLOCK)
WHERE hotel_id=@hotel AND id=@id;",cn,tx);
                Add(find,"@hotel",hotel,100); find.Parameters.Add("@id",SqlDbType.BigInt).Value=input.Id.Value;
                await using var r = await find.ExecuteReaderAsync(ct);
                if (!await r.ReadAsync(ct)) throw new CompanyAccountValidationException("Company not found in this hotel.");
                // Existing reservations identify companies by name, not stable company ID.
                if (!string.Equals(Text(r,0),name,StringComparison.Ordinal))
                    throw new CompanyAccountValidationException("Company names cannot be changed yet because existing reservations reference them by name.");
                existingUser=Text(r,1);
                if(input.CreateLogin && !Convert.ToBoolean(r[2]))
                    throw new CompanyAccountValidationException("Activate the company from the grid before creating its login.");
                if (input.CreateLogin && existingUser.Length!=0)
                    throw new CompanyAccountValidationException("A company login is already linked.");
            }
            else
            {
                await using var dup = new SqlCommand(@"
SELECT COUNT_BIG(*) FROM dbo.CompaniesTB WITH(UPDLOCK,HOLDLOCK)
WHERE hotel_id=@hotel AND LOWER(LTRIM(RTRIM(company)))=LOWER(@company);",cn,tx);
                Add(dup,"@hotel",hotel,100); Add(dup,"@company",name,250);
                if(Convert.ToInt64(await dup.ExecuteScalarAsync(ct))>0)
                    throw new CompanyAccountValidationException("This company already exists in this hotel.");
            }

            if(input.CreateLogin)
                existingUser=await InsertLoginAsync(cn,tx,hotel,input,ct);

            await using var save = new SqlCommand(input.Id.HasValue ? @"
UPDATE dbo.CompaniesTB SET contactperson=@person,email=@email,phoneno=@phone,address=@address,
 country=@country,registration_no=@registration,vat_no=@vat,contract_date=@start,contract_start_date=@start,contract_end_date=@end,tax_included_in_rate=@taxIncluded,allow_credit=@credit,
 account_user_id=@account,systemUser=@actor,systemName=@machine,ipAddress=@ip
WHERE hotel_id=@hotel AND id=@id;
IF @@ROWCOUNT<>1 THROW 51000,'Company update did not match one row.',1;
SELECT @id;" : @"
DECLARE @saved TABLE(id bigint);
INSERT INTO dbo.CompaniesTB(company,contactperson,email,phoneno,address,country,hotel_id,systemUser,
 systemName,ipAddress,registration_no,vat_no,contract_date,contract_start_date,contract_end_date,tax_included_in_rate,is_active,allow_credit,account_user_id)
OUTPUT inserted.id INTO @saved
VALUES(@company,@person,@email,@phone,@address,@country,@hotel,@actor,@machine,@ip,@registration,@vat,
 @start,@start,@end,@taxIncluded,1,@credit,@account);
SELECT id FROM @saved;",cn,tx);
            Add(save,"@hotel",hotel,100); Add(save,"@company",name,250);
            Add(save,"@person",Clean(input.ContactPerson),250); Add(save,"@email",Clean(input.Email),250);
            Add(save,"@phone",Clean(input.PhoneNo),100); Add(save,"@address",Clean(input.Address),500);
            Add(save,"@country",Clean(input.Country),150); Add(save,"@registration",Clean(input.RegistrationNo),100);
            Add(save,"@vat",Clean(input.VatNo),100); Add(save,"@actor",actor,200);
            Add(save,"@machine",Environment.MachineName,150); Add(save,"@ip",ip,100);
            save.Parameters.Add("@start",SqlDbType.Date).Value=(object?)input.ContractStartDate?.Date??DBNull.Value;
            save.Parameters.Add("@end",SqlDbType.Date).Value=(object?)input.ContractEndDate?.Date??DBNull.Value;
            save.Parameters.Add("@taxIncluded",SqlDbType.Bit).Value=(object?)input.TaxIncludedInRate??DBNull.Value;
            save.Parameters.Add("@credit",SqlDbType.Bit).Value=input.AllowCredit;
            save.Parameters.Add("@account",SqlDbType.NVarChar,100).Value=existingUser.Length==0?DBNull.Value:existingUser;
            if(input.Id.HasValue) save.Parameters.Add("@id",SqlDbType.BigInt).Value=input.Id.Value;
            var id=Convert.ToInt64(await save.ExecuteScalarAsync(ct));
            if(id<=0) throw new CompanyAccountValidationException("No company was saved.");

            if(input.CreateLogin)
            {
                await using var page = new SqlCommand(@"
IF NOT EXISTS(SELECT 1 FROM dbo.RolePagesTB WITH(UPDLOCK,HOLDLOCK)
 WHERE hotel_id=@hotel AND role='Council' AND page_name='FrontDeskCalender')
 INSERT INTO dbo.RolePagesTB(role,page_name,systemUser,systemName,ipAddress,hotel_id)
 VALUES('Council','FrontDeskCalender',@actor,@machine,@ip,@hotel);",cn,tx);
                Add(page,"@hotel",hotel,100); Add(page,"@actor",actor,200);
                Add(page,"@machine",Environment.MachineName,150); Add(page,"@ip",ip,100);
                await page.ExecuteNonQueryAsync(ct);
            }

            // Hotel-scoped, idempotent provisioning; do not modify other payment methods.
            await using (var paymentMethod = new SqlCommand(@"
IF NOT EXISTS (SELECT 1 FROM dbo.PaymentMethodTB WITH (UPDLOCK,HOLDLOCK)
 WHERE hotel_id=@hotel AND LOWER(LTRIM(RTRIM(method)))='bill to company')
BEGIN
    INSERT INTO dbo.PaymentMethodTB(method,hotel_id,user_id,orderid)
    SELECT 'Bill to Company',@hotel,@actor,ISNULL(MAX(TRY_CONVERT(int,orderid)),0)+1
      FROM dbo.PaymentMethodTB WITH (UPDLOCK,HOLDLOCK) WHERE hotel_id=@hotel;
END;",cn,tx))
            {
                Add(paymentMethod,"@hotel",hotel,100); Add(paymentMethod,"@actor",actor,200);
                await paymentMethod.ExecuteNonQueryAsync(ct);
            }

            // Return the saved row from the same transaction. Do not issue a second read after
            // committing: a failed follow-up read must not falsely report that a save rolled back.
            var saved=(await ReadRowsAsync(cn,tx,hotel,id,ct)).SingleOrDefault()
                ?? throw new CompanyAccountValidationException("Saved company could not be read.");
            await tx.CommitAsync(ct);
            return saved;
        }
        catch
        {
            try { await tx.RollbackAsync(CancellationToken.None); } catch { /* preserve original error */ }
            throw;
        }
    }

    // Inline status updates deliberately touch the company flag only. Login, credit
    // configuration and existing booking records are not changed by this action.
    public async Task<CompanyAccountRow> SetActiveAsync(string hotel,long id,bool active,string actor,
        string ip,CancellationToken ct)
    {
        await using var cn=new SqlConnection(_connectionString);
        await cn.OpenAsync(ct);
        await using var tx=(SqlTransaction)await cn.BeginTransactionAsync(IsolationLevel.ReadCommitted,ct);
        try
        {
            await using var cmd=new SqlCommand(@"
UPDATE dbo.CompaniesTB
SET is_active=@active,systemUser=@actor,systemName=@machine,ipAddress=@ip
WHERE hotel_id=@hotel AND id=@id;
SELECT @@ROWCOUNT;",cn,tx);
            Add(cmd,"@hotel",hotel,100);Add(cmd,"@actor",actor,200);
            Add(cmd,"@machine",Environment.MachineName,150);Add(cmd,"@ip",ip,100);
            cmd.Parameters.Add("@id",SqlDbType.BigInt).Value=id;
            cmd.Parameters.Add("@active",SqlDbType.Bit).Value=active;
            if(Convert.ToInt32(await cmd.ExecuteScalarAsync(ct))!=1)
                throw new CompanyAccountValidationException("Company not found in this hotel.");
            var saved=(await ReadRowsAsync(cn,tx,hotel,id,ct)).SingleOrDefault()
                ?? throw new CompanyAccountValidationException("Updated company could not be read.");
            await tx.CommitAsync(ct);
            return saved;
        }
        catch
        {
            try { await tx.RollbackAsync(CancellationToken.None); } catch { }
            throw;
        }
    }

    private static async Task<string> InsertLoginAsync(SqlConnection cn,SqlTransaction tx,string hotel,
        CompanyAccountInput input,CancellationToken ct)
    {
        var username=Clean(input.Username); var email=Clean(input.LoginEmail);
        await using(var dup=new SqlCommand(@"
SELECT COUNT_BIG(*) FROM dbo.Hms_accounts WITH(UPDLOCK,HOLDLOCK)
WHERE LOWER(LTRIM(RTRIM(username))) IN (LOWER(@username),LOWER(@email))
   OR LOWER(LTRIM(RTRIM(email))) IN (LOWER(@username),LOWER(@email));",cn,tx))
        {
            Add(dup,"@username",username,80);Add(dup,"@email",email,250);
            if(Convert.ToInt64(await dup.ExecuteScalarAsync(ct))>0)
                throw new CompanyAccountValidationException("Username or email is already in use.");
        }

        // Inspect the actual key/date types; do not assume an identity or override a database default.
        var columns=new Dictionary<string,AccountColumn>(StringComparer.OrdinalIgnoreCase);
        await using(var schema=new SqlCommand(@"
SELECT c.name, TYPE_NAME(c.system_type_id),c.max_length,c.precision,c.is_identity,
 c.is_nullable,c.default_object_id,c.is_computed
FROM sys.columns c WHERE c.object_id=OBJECT_ID(N'dbo.Hms_accounts');",cn,tx))
        await using(var r=await schema.ExecuteReaderAsync(ct))
            while(await r.ReadAsync(ct))
                columns[Text(r,0)]=new(Text(r,1),Convert.ToInt32(r.GetValue(2)),Convert.ToInt32(r.GetValue(3)),
                    r.GetBoolean(4),r.GetBoolean(5),Convert.ToInt32(r.GetValue(6))!=0,r.GetBoolean(7));

        if(!columns.TryGetValue("user_id",out var userKey) || !columns.TryGetValue("registration_date",out var regDate))
            throw new CompanyAccountValidationException("User account structure has not been configured.");

        // Use the owner's hotel details/expiry rather than granting another property or a new subscription.
        // The company user does not inherit hotel pages or other users' room permissions.
        string? newId=null;
        if(!userKey.Identity)
        {
            var isText=userKey.Type is "varchar" or "nvarchar" or "char" or "nchar";
            var chars=userKey.Type is "nvarchar" or "nchar" ? userKey.Length/2 : userKey.Length;
            if(userKey.Type=="uniqueidentifier") newId=Guid.NewGuid().ToString();
            else if(userKey.Type=="bigint" || ((userKey.Type is "decimal" or "numeric") && userKey.Precision>=18)
                || (isText && (chars>=18 || userKey.Length==-1)))
                newId=DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture);
            else if(userKey.Type=="int" || (isText && chars>=10))
            {
                await using var next=new SqlCommand(@"
SELECT ISNULL(MAX(TRY_CONVERT(bigint,user_id)),0)+1 FROM dbo.Hms_accounts WITH(UPDLOCK,HOLDLOCK);",cn,tx);
                var value=Convert.ToInt64(await next.ExecuteScalarAsync(ct));
                if(value>int.MaxValue) throw new CompanyAccountValidationException("User ID range is exhausted; ask an administrator.");
                newId=value.ToString(CultureInfo.InvariantCulture);
            }
            else throw new CompanyAccountValidationException("Unsupported user ID type. Ask the administrator to configure account creation.");

            await using var clash=new SqlCommand(@"
SELECT COUNT_BIG(*) FROM dbo.Hms_accounts WITH(UPDLOCK,HOLDLOCK) WHERE CONVERT(nvarchar(100),user_id)=@newId;",cn,tx);
            Add(clash,"@newId",newId,100);
            if(Convert.ToInt64(await clash.ExecuteScalarAsync(ct))>0)
                throw new CompanyAccountValidationException("A user ID could not be allocated. Please retry.");
        }
        var insertColumns="hotelname,username,email,activestatus,[password],role,hotel_id,parentid,hotel_role,expiry_date,registration_date,subscription_type,fullname,allow_hotel_pages";
        // Use an empty non-parent hotel_role. Hotel scope, not a copied parent's role, governs this account.
        var selectValues="hotelname,@username,@email,'ACTIVE',@password,'Council',hotel_id,parentid,'',expiry_date,@registered,subscription_type,@fullname,0";
        if(!userKey.Identity) { insertColumns+=",user_id"; selectValues+=",@newId"; }
        // Some legacy schemas require unused council-profile columns to be non-null.
        // Populate only known textual fields, and only when the actual definition requires them.
        var profile=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase)
        {
            ["council_regno"]=Clean(input.RegistrationNo), ["contact_name"]=Clean(input.ContactPerson),
            ["contact_email"]=Clean(input.Email), ["contact_no"]=Clean(input.PhoneNo),
            ["council_address"]=Clean(input.Address), ["city"]="", ["postcode"]="",
            ["website_url"]="", ["council_type"]="", ["officer_name"]="", ["position"]=""
        };
        var extra=new List<(string Column,string Parameter,string Value)>();
        foreach(var field in profile)
        {
            if(columns.TryGetValue(field.Key,out var col) && !col.Nullable && !col.Default
                && !col.Identity && !col.Computed && (col.Type is "varchar" or "nvarchar" or "char" or "nchar"))
            {
                var param="@profile"+extra.Count;
                insertColumns+=","+field.Key; selectValues+=","+param;
                extra.Add((field.Key,param,field.Value));
            }
        }
        var supplied=insertColumns.Replace("[","").Replace("]","").Split(',').ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missing=columns.Where(c=>!c.Value.Nullable && !c.Value.Default && !c.Value.Identity
            && !c.Value.Computed && c.Value.Type!="timestamp" && c.Value.Type!="rowversion"
            && !supplied.Contains(c.Key)).Select(c=>c.Key).ToList();
        if(missing.Count!=0)
            throw new CompanyAccountValidationException("Account setup requires additional fields: "+string.Join(", ",missing)+". Please contact your administrator.");
        await using var insert=new SqlCommand($@"
DECLARE @new TABLE(user_id nvarchar(100));
INSERT INTO dbo.Hms_accounts({insertColumns})
OUTPUT CONVERT(nvarchar(100),inserted.user_id) INTO @new
SELECT TOP (1) {selectValues}
FROM dbo.Hms_accounts
WHERE hotel_id=@hotel AND role='hotel' AND activestatus='ACTIVE'
ORDER BY hid DESC;
SELECT user_id FROM @new;",cn,tx);
        Add(insert,"@hotel",hotel,100);Add(insert,"@username",username,80);
        Add(insert,"@email",email,250);Add(insert,"@fullname",Clean(input.FullName),160);
        // Legacy compatibility only: LoginService compares this exact UTF-8 Base64 value.
        // Never read, log or return the submitted or encoded password.
        Add(insert,"@password",Convert.ToBase64String(Encoding.UTF8.GetBytes(input.Password!)),512);
        if(newId!=null) Add(insert,"@newId",newId,100);
        foreach(var field in extra) Add(insert,field.Parameter,field.Value,500);
        if(regDate.Type is "date" or "datetime" or "datetime2" or "smalldatetime" or "datetimeoffset")
            insert.Parameters.Add("@registered",SqlDbType.DateTime2).Value=DateTime.Now;
        else Add(insert,"@registered",DateTime.Now.ToString("dd/MM/yyyy",CultureInfo.InvariantCulture),30);
        var result=Convert.ToString(await insert.ExecuteScalarAsync(ct),CultureInfo.InvariantCulture)?.Trim();
        if(string.IsNullOrEmpty(result))
            throw new CompanyAccountValidationException("No active hotel account was found to create the company login.");
        return result;
    }

    private sealed record AccountColumn(string Type,int Length,int Precision,bool Identity,bool Nullable,bool Default,bool Computed);
    private static string Clean(string? value)=>value?.Trim()??"";
    private static string Text(SqlDataReader r,int i)=>r.IsDBNull(i)?"":Convert.ToString(r.GetValue(i),CultureInfo.InvariantCulture)?.Trim()??"";
    private static void Add(SqlCommand cmd,string name,string? value,int size) =>
        cmd.Parameters.Add(name,SqlDbType.NVarChar,size).Value=value??"";
}

public sealed class CompanyAccountValidationException : Exception
{
    public CompanyAccountValidationException(string message):base(message) {}
}
