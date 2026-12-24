#nullable enable

namespace Orapmshms.Models;

/// <summary>
/// Who did it, for LogTB and ErrorLogTB.
///
/// The legacy page filled the log's username from the "UN" query-string parameter
/// (Base64) and the IP from the X-Forwarded-For header, which meant the caller wrote
/// their own audit trail. Both come from the server here: the username from the
/// session, the IP from the socket.
/// </summary>
public sealed class UserListAudit
{
    public string UserName { get; set; } = string.Empty;

    /// <summary>
    /// What the legacy InsertLog() put in LogTB.system: the signed-in identity, i.e.
    /// who acted. Kept so any report already reading that column still means the
    /// same thing. ErrorLogTB.system stays the machine name, as it was.
    /// </summary>
    public string ActedBy { get; set; } = string.Empty;

    public string IpAddress { get; set; } = string.Empty;

    public string MachineName { get; set; } = string.Empty;
}
