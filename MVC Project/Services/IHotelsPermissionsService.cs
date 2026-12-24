#nullable enable

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Orapmshms.Models;

namespace Orapmshms.Services;

/// <summary>
/// The two reads the Hotels Permissions page adds on top of what Assign Module
/// (PagesToHotel) and Hotel Permissions (AssignHotelActionPermissions) already
/// read. Every write still goes through those two modules' own services.
/// </summary>
public interface IHotelsPermissionsService
{
    /// <summary>Every active action, with the page (AddMenuTB) it belongs to.</summary>
    Task<List<HotelsPermissionsAction>> GetPageActionsAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Each property's e-mail (the key Assign Module uses) with its hotel and
    /// user id (the "hotelId|userId" key Hotel Permissions uses).
    /// </summary>
    Task<List<HotelsPermissionsHotelKey>> GetHotelKeysAsync(CancellationToken cancellationToken);
}
