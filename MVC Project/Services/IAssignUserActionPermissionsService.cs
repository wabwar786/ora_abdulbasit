#nullable enable

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Orapmshms.Models;

namespace Orapmshms.Services;

/// <summary>
/// Data access for Assign User Action Permissions.
///
/// Only an interface and its one implementation live in Services/ - no POCO, no options
/// class, no custom exception type. The controller resolves this from DI when Program.cs
/// happens to register it and builds the implementation itself when it does not, so the
/// module needs no line in Program.cs and nothing shared is touched.
/// </summary>
public interface IAssignUserActionPermissionsService
{
    /// <summary>The staff accounts of the caller's own property, for the multi-select.</summary>
    Task<List<AssignUserActionPermissionsUserOption>> LoadUsersAsync(
        AssignUserActionPermissionsScope scope, CancellationToken cancellationToken);

    /// <summary>
    /// The category cards for the users now selected: the pages EVERY one of them has,
    /// with only the actions this property is itself allowed.
    /// </summary>
    Task<AssignUserActionPermissionsCardsModel> LoadCardsAsync(
        IReadOnlyList<string> userKeys,
        AssignUserActionPermissionsScope scope,
        CancellationToken cancellationToken);

    /// <summary>Writes the ticked actions for every selected user, in one transaction.</summary>
    Task<AssignUserActionPermissionsSaveResult> SaveAsync(
        AssignUserActionPermissionsSaveRequest request,
        AssignUserActionPermissionsScope scope,
        CancellationToken cancellationToken);
}
