#nullable enable

namespace Orapmshms.Models;

/// <summary>The JSON the Save POST replies with. Never carries a database message.</summary>
public sealed class SuperActionPermissionsSaveResult
{
    public bool Ok { get; set; }

    public string Message { get; set; } = string.Empty;

    /// <summary>How many users were written, for the toast line.</summary>
    public int UserCount { get; set; }

    /// <summary>How many permission pairs the save covered, for the toast line.</summary>
    public int PermissionCount { get; set; }

    public static SuperActionPermissionsSaveResult Fail(string message) =>
        new SuperActionPermissionsSaveResult { Ok = false, Message = message };

    public static SuperActionPermissionsSaveResult Success(int users, int permissions) =>
        new SuperActionPermissionsSaveResult
        {
            Ok = true,
            Message = "Permissions saved.",
            UserCount = users,
            PermissionCount = permissions
        };
}
