#nullable enable

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Orapmshms.Models;

namespace Orapmshms.Services;

public interface ISuperActionPermissionsService
{
    /// <summary>The hotels the signed-in account may work on, Main Users first.</summary>
    Task<List<SuperActionPermissionsHotelOption>> LoadHotelsAsync(
        SuperActionPermissionsScope scope, CancellationToken cancellationToken);

    /// <summary>The user accounts of those hotels.</summary>
    Task<List<SuperActionPermissionsUserOption>> LoadUsersAsync(
        IReadOnlyList<string> hotelKeys,
        SuperActionPermissionsScope scope,
        CancellationToken cancellationToken);

    /// <summary>
    /// The pages every selected user already has, the actions those pages allow across
    /// all of the selected hotels, and which of them every selected user already allows.
    /// </summary>
    Task<SuperActionPermissionsCardsModel> LoadCardsAsync(
        IReadOnlyList<string> hotelKeys,
        IReadOnlyList<string> userKeys,
        SuperActionPermissionsScope scope,
        CancellationToken cancellationToken);

    /// <summary>Writes the permissions for every selected user.</summary>
    Task<SuperActionPermissionsSaveResult> SaveAsync(
        SuperActionPermissionsSaveRequest request,
        SuperActionPermissionsScope scope,
        CancellationToken cancellationToken);
}
