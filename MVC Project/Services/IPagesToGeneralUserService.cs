#nullable enable

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Orapmshms.Models;

namespace Orapmshms.Services;

/// <summary>
/// PagesToGeneralUser data access. Everything the page does against the database is
/// behind this interface, so the controller never holds a connection.
/// </summary>
public interface IPagesToGeneralUserService
{
    /// <summary>AddMenuTB, in the legacy page's order.</summary>
    Task<List<PagesToGeneralUserPageRow>> GetPagesAsync(CancellationToken ct);

    /// <summary>The general-user population - one definition, used everywhere.</summary>
    Task<List<PagesToGeneralUserAccount>> GetGeneralUsersAsync(CancellationToken ct);

    /// <summary>
    /// page_name -> support for one general user. Null means the read failed, which is
    /// NOT the same as "this user has nothing" and must not be shown as an empty preview.
    /// </summary>
    Task<Dictionary<string, int>?> GetAllocatedAsync(string accountUserId, CancellationToken ct);

    /// <summary>Hms_accounts.role for the caller. Null means no row was found or the read failed.</summary>
    Task<string?> GetRoleAsync(string userId, CancellationToken ct);

    /// <summary>
    /// Writes the chosen pages to the chosen general users. The page details are read
    /// from AddMenuTB on the server; the browser only sends page names.
    /// </summary>
    Task<PagesToGeneralUserResult> AllocateAsync(
        IReadOnlyList<string> pageNames,
        IReadOnlyList<string> accountUserIds,
        bool allGeneralUsers,
        PagesToGeneralUserAudit audit,
        CancellationToken ct);

    /// <summary>Removes the chosen pages from one general user, in one transaction.</summary>
    Task<PagesToGeneralUserResult> RemoveAsync(
        string accountUserId,
        IReadOnlyList<string> pageNames,
        PagesToGeneralUserAudit audit,
        CancellationToken ct);

    /// <summary>LogTB, in the legacy page's column order. Never throws.</summary>
    Task WriteLogAsync(string description, PagesToGeneralUserAudit audit, CancellationToken ct);

    /// <summary>ErrorLogTB with page_name = 'PagesToGeneralUser'. Never throws.</summary>
    Task LogExceptionAsync(string message, PagesToGeneralUserAudit audit, CancellationToken ct);
}
