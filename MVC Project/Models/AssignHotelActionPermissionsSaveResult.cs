#nullable enable

namespace Orapmshms.Models;

/// <summary>The JSON the Save POST replies with. Never carries a database message.</summary>
public sealed class AssignHotelActionPermissionsSaveResult
{
    public bool Ok { get; set; }

    public string Message { get; set; } = string.Empty;

    /// <summary>How many hotels were written, for the toast line.</summary>
    public int HotelCount { get; set; }

    /// <summary>How many permission rows the save covered, for the toast line.</summary>
    public int PermissionCount { get; set; }

    public static AssignHotelActionPermissionsSaveResult Fail(string message) =>
        new AssignHotelActionPermissionsSaveResult { Ok = false, Message = message };

    public static AssignHotelActionPermissionsSaveResult Success(int hotels, int permissions) =>
        new AssignHotelActionPermissionsSaveResult
        {
            Ok = true,
            Message = "Hotel permissions saved.",
            HotelCount = hotels,
            PermissionCount = permissions
        };
}
