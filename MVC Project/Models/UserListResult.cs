#nullable enable

namespace Orapmshms.Models;

/// <summary>
/// What a password change or a status switch answers with. Message carries the legacy
/// page's own sentences, word for word.
/// </summary>
public sealed class UserListResult
{
    public bool Ok { get; set; }

    public string Message { get; set; } = string.Empty;

    /// <summary>After a status switch: the status the row now holds (ACTIVE / INACTIVE).</summary>
    public string Status { get; set; } = string.Empty;

    public static UserListResult Fail(string message) =>
        new UserListResult { Ok = false, Message = message };

    public static UserListResult Done(string message, string status = "") =>
        new UserListResult { Ok = true, Message = message, Status = status };
}
