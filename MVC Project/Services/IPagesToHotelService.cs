#nullable enable

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Orapmshms.Models;

namespace Orapmshms.Services;

public interface IPagesToHotelService
{
    /// <summary>LoadAllPages - every row of AddMenuTB, category order first.</summary>
    Task<List<PagesToHotelPage>> GetPagesAsync(CancellationToken cancellationToken);

    /// <summary>GetDDLHotels - the one query both hotel lists were bound to.</summary>
    Task<List<PagesToHotelHotel>> GetHotelsAsync(CancellationToken cancellationToken);

    /// <summary>
    /// CheckedPages - what the previewed property already has.
    /// NULL means the property is not in Hms_accounts at all, which the page
    /// reported as "Hotel Does Not Exist!"; an empty list means it is there
    /// and has no pages. The two are not the same thing.
    /// </summary>
    Task<List<PagesToHotelAllocated>?> GetAllocatedAsync(
        string email, CancellationToken cancellationToken);

    /// <summary>btn_AllocateMultiClick and btn_AllocateAllClick.</summary>
    Task<PagesToHotelResult> AllocateAsync(
        PagesToHotelAllocateRequest request,
        PagesToHotelCaller caller,
        CancellationToken cancellationToken);

    /// <summary>DeleteCheckedPagesData - the preview property only.</summary>
    Task<PagesToHotelResult> RemoveAsync(
        PagesToHotelRemoveRequest request,
        PagesToHotelCaller caller,
        CancellationToken cancellationToken);

    /// <summary>
    /// Whether this caller may write. The page read the role from ?rl= - a
    /// base64 value typed by whoever sent the request - so anyone could
    /// allocate to every property in the system by editing a link.
    /// </summary>
    Task<bool> IsSuperUserAsync(string userId, CancellationToken cancellationToken);
}
