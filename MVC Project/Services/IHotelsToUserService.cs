#nullable enable

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Orapmshms.Models;

namespace Orapmshms.Services;

public interface IHotelsToUserService
{
    /// <summary>
    /// Users dropdown - legacy GetDDLHotels(). The list and the objects in it belong to
    /// the caller, which edits them; never hand out a cached instance here.
    /// </summary>
    Task<List<HotelsToUserAccount>> GetUsersAsync(CancellationToken cancellationToken);

    /// <summary>
    /// How many UserHotelAccess rows each account already has, in one grouped read.
    /// Only used to tell the operator what an Allocate is about to replace.
    /// Returns NULL when the read itself failed - an empty map would mean "every account
    /// holds nothing", which would switch the replace warning off exactly when it matters.
    /// </summary>
    Task<Dictionary<string, int>?> GetAllocatedCountsAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Every account's hotels (UserHotelAccess), keyed by user id. Used by Create User &amp;
    /// Access to tick a user's hotels when the user is opened for editing.
    /// </summary>
    Task<Dictionary<string, List<string>>> GetAccessAsync(CancellationToken cancellationToken);

    /// <summary>Hotel cards - legacy bindData().</summary>
    Task<List<HotelsToUserHotel>> GetHotelsAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Role of the signed-in account, read from the database - never from the query string.
    /// Returns null when the row is missing or the lookup itself failed, so the caller can
    /// say "something went wrong" instead of "you are not allowed".
    /// </summary>
    Task<string?> GetRoleAsync(string userId, CancellationToken cancellationToken);

    /// <summary>True only when userId is a real user account (Hms_accounts, hotel_id = '-1').</summary>
    Task<bool> IsAllocatableUserAsync(string userId, CancellationToken cancellationToken);

    /// <summary>
    /// Legacy btn_AllocateClick: one transaction, DELETE every row for the user then INSERT
    /// the chosen hotels. Only ids that really exist in HotelsSignUpTB are written.
    /// Returns how many rows were inserted.
    /// </summary>
    /// <summary>
    /// Takes every hotel away from the user: the DELETE of <see cref="AllocateAsync"/> on its
    /// own, for when no hotel is left ticked. Returns how many rows were removed.
    /// </summary>
    Task<int> ClearAsync(string userId, CancellationToken cancellationToken);

    Task<int> AllocateAsync(
        string userId,
        IReadOnlyList<string> hotelIds,
        CancellationToken cancellationToken);

    /// <summary>Legacy InsertLog() - LogTB. Never throws.</summary>
    Task WriteLogAsync(
        string hotelId,
        string userName,
        string systemUser,
        string description,
        CancellationToken cancellationToken);

    /// <summary>Legacy LogException() - ErrorLogTB. Never throws.</summary>
    Task WriteErrorLogAsync(
        string hotelId,
        string userName,
        string description,
        CancellationToken cancellationToken);
}
