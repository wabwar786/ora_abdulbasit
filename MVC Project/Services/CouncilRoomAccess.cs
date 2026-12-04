using System.Data;
using Microsoft.Data.SqlClient;

namespace Orapmshms.Services;

// Match the existing calendar's hotel/user/room assignment rule.
// Do not apply assignment date restrictions that the daily calendar does not use.
internal static class CouncilRoomAccess
{
    internal static async Task<HashSet<string>> LoadAsync(
        SqlConnection cn, SqlTransaction? tx, string hotelId, string userId,
        CancellationToken ct, bool categories = false, string? category = null)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        const string sql = @"
SELECT DISTINCT LTRIM(RTRIM(ISNULL(r.room_no,''))) AS RoomNo,
                LTRIM(RTRIM(ISNULL(r.room_category,''))) AS CategoryName
FROM dbo.RoomsTB r
INNER JOIN dbo.UserRoomAccess ura ON ura.HotelId=r.Hotel_id AND ura.RoomNo=r.room_no
WHERE r.Hotel_id=@hotel AND CONVERT(varchar(100),ura.UserId)=@user
  AND NULLIF(LTRIM(RTRIM(ISNULL(r.room_no,''))),'') IS NOT NULL
  AND UPPER(LTRIM(RTRIM(r.room_no)))<>'UNASSIGNED'
  AND (@category IS NULL OR LTRIM(RTRIM(ISNULL(r.room_category,'')))=@category);";
        await using var cmd = new SqlCommand(sql, cn, tx);
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@user", SqlDbType.VarChar, 100).Value = userId;
        cmd.Parameters.Add("@category", SqlDbType.VarChar, 180).Value = (object?)category?.Trim() ?? DBNull.Value;
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct))
        {
            var value = Convert.ToString(rd[categories ? "CategoryName" : "RoomNo"])?.Trim();
            if (!string.IsNullOrEmpty(value)) result.Add(value);
        }
        return result;
    }

    internal static async Task<bool> HasRatePlanAsync(SqlConnection cn, SqlTransaction? tx,
        string hotelId, string userId, string category, string planId, CancellationToken ct)
    {
        const string sql = @"
SELECT TOP (1) 1 FROM dbo.UserRatePlanAccess ura
INNER JOIN dbo.category_plan cp ON cp.hotel_id=ura.hotel_id AND cp.localplanid=ura.LocalPlanId
WHERE CONVERT(varchar(50),ura.hotel_id)=@hotel AND CONVERT(varchar(100),ura.UserId)=@user
  AND CONVERT(varchar(100),cp.localplanid)=@plan
  AND LTRIM(RTRIM(ISNULL(cp.category,'')))=@category;";
        await using var cmd = new SqlCommand(sql, cn, tx);
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@user", SqlDbType.VarChar, 100).Value = userId;
        cmd.Parameters.Add("@category", SqlDbType.VarChar, 180).Value = category.Trim();
        cmd.Parameters.Add("@plan", SqlDbType.VarChar, 100).Value = planId.Trim();
        return await cmd.ExecuteScalarAsync(ct) != null;
    }
}
