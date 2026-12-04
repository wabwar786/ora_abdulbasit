using System.Data;
using Microsoft.Data.SqlClient;

namespace Orapmshms.Services;

// Local to Calendar. Do not use this policy to change other pages.
public sealed class FrontDeskCalendarActionScope
{
    public bool IsLegacyAccount { get; private set; }
    public Dictionary<string, bool> Actions { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool Allows(string action) => IsLegacyAccount || (Actions.TryGetValue(action, out var allowed) && allowed);

    public static async Task<FrontDeskCalendarActionScope> LoadAsync(string connectionString, string hotelId, string userId, CancellationToken ct)
    {
        var result = new FrontDeskCalendarActionScope();
        if (string.IsNullOrWhiteSpace(hotelId) || string.IsNullOrWhiteSpace(userId)) return result;
        try
        {
            await using var cn = new SqlConnection(connectionString);
            await cn.OpenAsync(ct);
            await using (var account = new SqlCommand(@"
SELECT TOP (1) CONVERT(varchar(100),hotel_id), LOWER(LTRIM(RTRIM(ISNULL(role,''))))
FROM dbo.Hms_accounts
WHERE CONVERT(varchar(100),user_id)=@user
ORDER BY CASE WHEN CONVERT(varchar(100),hotel_id)='-1' THEN 0 WHEN CONVERT(varchar(100),hotel_id)=@hotel THEN 1 ELSE 2 END;", cn))
            {
                account.Parameters.Add("@user", SqlDbType.VarChar, 100).Value = userId;
                account.Parameters.Add("@hotel", SqlDbType.VarChar, 100).Value = hotelId;
                await using var r = await account.ExecuteReaderAsync(ct);
                if (!await r.ReadAsync(ct)) return result;
                result.IsLegacyAccount = Convert.ToString(r.GetValue(0)) == "-1" || Convert.ToString(r.GetValue(1)) == "hotel";
            }
            if (result.IsLegacyAccount) return result;
            await using var cmd = new SqlCommand(@"
SELECT pa.action_name, ISNULL(p.is_allowed,0) AS allowed
FROM dbo.PageActionsTB pa
OUTER APPLY (
 SELECT TOP (1) u.is_allowed
 FROM dbo.UserActionPermissionsTB u
 WHERE u.menuid=pa.menuid AND u.action_id=pa.action_id
   AND CONVERT(varchar(100),u.user_id)=@user
   AND CONVERT(varchar(100),u.hotel_id)=@hotel
   AND LOWER(LTRIM(RTRIM(ISNULL(u.permission_for,''))))<>'hotel'
   AND ISNULL(u.is_active,0)=1
 ORDER BY ISNULL(u.updated_date,u.created_date) DESC, u.permission_id DESC
) p
WHERE pa.menuid=721 AND ISNULL(pa.is_active,0)=1;", cn);
            cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 100).Value = hotelId;
            cmd.Parameters.Add("@user", SqlDbType.VarChar, 100).Value = userId;
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            while (await rd.ReadAsync(ct))
            {
                var name = Convert.ToString(rd.GetValue(0))?.Trim() ?? "";
                var allowed = Convert.ToInt32(rd.GetValue(1)) == 1;
                if (name.Length > 0) result.Actions[name] = allowed && (!result.Actions.TryGetValue(name, out var prior) || prior);
            }
            return result;
        }
        catch (SqlException) { return new FrontDeskCalendarActionScope(); }
    }
}
