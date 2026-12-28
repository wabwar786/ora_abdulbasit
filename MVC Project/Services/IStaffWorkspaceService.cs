using Orapmshms.Models;

namespace Orapmshms.Services;

/// <summary>
/// The few reads and the two writes the User Management workspace needs on top of the three existing
/// services (IHmssignupService, IPagesToUsersService, IAssignUserActionPermissionsService). Those
/// three are not changed; every add / edit / delete / allocate / permission save still goes through them.
/// Only an interface and its one implementation live in Services/. The controllers take this from DI
/// when it is registered and build it themselves when it is not, so Program.cs does not change.
/// </summary>
public interface IStaffWorkspaceService
{
    /// <summary>role -> home page (RolePagesTB.page_name) for this hotel.</summary>
    Task<Dictionary<string, string>> GetRoleHomePagesAsync(string hotelId, CancellationToken cancellationToken = default);

    /// <summary>Hms_accounts.user_id -> how many of the hotel's pages that user has (PagesToUserTB).</summary>
    Task<Dictionary<string, int>> GetPageCountsAsync(string hotelId, CancellationToken cancellationToken = default);

    /// <summary>ACTIVE / INACTIVE for one staff user. Never the hotel's main account, never your own account, never the last active admin.</summary>
    Task<HmssignupResult> SetStatusAsync(BulkCheckinUserContext actor, string id, bool active, CancellationToken cancellationToken = default);

    /// <summary>Full name and e-mail / phone of one staff user (build 20261228s3). Never the hotel's main account; the username is not changed.</summary>
    Task<HmssignupResult> UpdateDetailsAsync(BulkCheckinUserContext actor, string id, string fullName, string email, CancellationToken cancellationToken = default);

    /// <summary>One user's permissions over all of the hotel's pages. See <see cref="StaffWorkspaceAccess"/>.</summary>
    Task<StaffWorkspaceAccess> LoadAccessAsync(string hotelId, string userId, CancellationToken cancellationToken = default);
}
