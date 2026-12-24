#nullable enable

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Orapmshms.Models;

namespace Orapmshms.Services;

public interface IAssignHotelActionPermissionsService
{
    /// <summary>The hotels the signed-in account may work on.</summary>
    Task<List<AssignHotelActionPermissionsHotelOption>> LoadHotelsAsync(
        AssignHotelActionPermissionsScope scope, CancellationToken cancellationToken);

    /// <summary>
    /// The pages those hotels have in common, their actions, and which actions every one
    /// of them already allows.
    /// </summary>
    Task<AssignHotelActionPermissionsCardsModel> LoadCardsAsync(
        IReadOnlyList<string> hotelKeys,
        AssignHotelActionPermissionsScope scope,
        CancellationToken cancellationToken);

    /// <summary>
    /// Writes the permissions for the chosen hotels, and for every user account those
    /// hotels own, inside one transaction.
    /// </summary>
    Task<AssignHotelActionPermissionsSaveResult> SaveAsync(
        AssignHotelActionPermissionsSaveRequest request,
        AssignHotelActionPermissionsScope scope,
        CancellationToken cancellationToken);
}
