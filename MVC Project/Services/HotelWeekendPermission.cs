using System.Data;
using Microsoft.Data.SqlClient;

namespace Orapmshms.Services;

/// <summary>
/// Single property-wide, display-only action for both Calendar and Availability.
/// Unconfigured, disabled, inactive, or inaccessible permissions use Sat/Sun.
/// </summary>
public static class HotelWeekendPermission
{
    public const string ActionName = "FridaySaturdayWeekend";
    public const int CalendarMenuId = 721;

    public static async Task<bool> IsFridaySaturdayAsync(
        string connectionString, string hotelId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(hotelId) || hotelId.Trim().Length > 100)
            return false;

        // Use the existing HOTEL grant only. Do not use the default-allow legacy
        // role/permission helpers or allow user-specific/global grants to override
        // the selected property's weekend display.
        // If the action is missing, duplicated, inactive or has no allowed grant,
        // the default remains Saturday and Sunday.
        const string sql = @"
SELECT CASE WHEN COUNT(*) = 1
    AND MIN(CASE WHEN ISNULL(h.is_allowed,0)=1 THEN 1 ELSE 0 END) = 1
    THEN 1 ELSE 0 END
FROM dbo.PageActionsTB pa
OUTER APPLY
(
    SELECT TOP (1) u.is_allowed
    FROM dbo.UserActionPermissionsTB u
    WHERE u.menuid = pa.menuid AND u.action_id = pa.action_id
      AND CONVERT(varchar(100),u.hotel_id) = @hotel
      AND LOWER(LTRIM(RTRIM(ISNULL(u.permission_for,'')))) = 'hotel'
      AND ISNULL(u.is_active,0) = 1
    ORDER BY ISNULL(u.updated_date,u.created_date) DESC,u.permission_id DESC
) h
WHERE pa.menuid = @menu
  AND LOWER(LTRIM(RTRIM(ISNULL(pa.action_name,'')))) = LOWER(@action)
  AND ISNULL(pa.is_active,0) = 1;";

        try
        {
            await using var cn = new SqlConnection(connectionString);
            await using var cmd = new SqlCommand(sql, cn) { CommandTimeout = 5 };
            cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 100).Value = hotelId.Trim();
            cmd.Parameters.Add("@menu", SqlDbType.Int).Value = CalendarMenuId;
            cmd.Parameters.Add("@action", SqlDbType.NVarChar, 100).Value = ActionName;
            await cn.OpenAsync(ct);
            return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) == 1;
        }
        catch (SqlException ex) when (!ct.IsCancellationRequested)
        {
            System.Diagnostics.Trace.TraceWarning(
                "Weekend display permission lookup failed (SQL error {0}); using Sat/Sun.", ex.Number);
            return false;
        }
    }
}
