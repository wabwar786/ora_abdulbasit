#nullable enable

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Orapmshms.Models;

namespace Orapmshms.Services;

/// <summary>
/// CreateUser data access. Everything this page does against the database is behind this
/// interface, so the controller never holds a connection.
/// </summary>
public interface ICreateUserService
{
    /// <summary>Hms_accounts, in the legacy list query's order and filter.</summary>
    Task<List<CreateUserRow>> GetUsersAsync(CancellationToken ct);

    /// <summary>RoleTB joined to its home page in RolePagesTB.</summary>
    Task<List<CreateUserRole>> GetRolesAsync(CancellationToken ct);

    /// <summary>The same list, plus any role belonging to the caller's own hotel.</summary>
    Task<List<CreateUserRole>> GetRolesAsync(string callerHotelId, CancellationToken ct);

    /// <summary>AddMenuTB, for the Home Page dropdowns.</summary>
    Task<List<CreateUserPage>> GetPagesAsync(CancellationToken ct);

    /// <summary>Hms_accounts.role for the caller. Null means no row was found or the read failed.</summary>
    Task<string?> GetRoleAsync(string userId, CancellationToken ct);

    /// <summary>
    /// The caller's own hid and hotel id, resolved on the server. Empty strings mean the
    /// caller could not be identified - callers of this must then fail CLOSED.
    /// </summary>
    Task<(string Hid, string HotelId)> GetSelfAsync(string identity, CancellationToken ct);

    /// <summary>Creates a user. The duplicate check and the insert run in one transaction.</summary>
    Task<CreateUserResult> CreateAsync(CreateUserSaveRequest request, CreateUserAudit audit, CancellationToken ct);

    /// <summary>
    /// Updates a user's full name, email / phone (since v2.3), role and permission, and the
    /// password when one was typed. A changed email must not belong to another login of this
    /// page. The username is NOT updatable, as the legacy page had it read-only.
    /// </summary>
    Task<CreateUserResult> UpdateAsync(CreateUserSaveRequest request, CreateUserAudit audit, CancellationToken ct);

    /// <summary>Deletes one user, scoped to the page's own population.</summary>
    Task<CreateUserResult> DeleteAsync(string hid, CreateUserAudit audit, CancellationToken ct);

    /// <summary>Flips allow_hotel_pages for one user, scoped to the page's own population.</summary>
    Task<CreateUserResult> ToggleAllowAsync(string hid, CreateUserAudit audit, CancellationToken ct);

    /// <summary>Adds a role and its home page. Both inserts run in one transaction.</summary>
    Task<CreateUserResult> AddRoleAsync(string role, string homePage, CreateUserAudit audit, CancellationToken ct);

    /// <summary>Points an existing role at a different home page.</summary>
    Task<CreateUserResult> EditRoleAsync(string role, string homePage, CreateUserAudit audit, CancellationToken ct);

    /// <summary>LogTB, in the legacy page's column order. Never throws.</summary>
    Task WriteLogAsync(string description, CreateUserAudit audit, CancellationToken ct);

    /// <summary>ErrorLogTB with page_name = 'CreateUser'. Never throws.</summary>
    Task LogExceptionAsync(string message, CreateUserAudit audit, CancellationToken ct);
}
