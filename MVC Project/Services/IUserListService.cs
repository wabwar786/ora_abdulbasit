#nullable enable

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Orapmshms.Models;

namespace Orapmshms.Services;

public interface IUserListService
{
    /// <summary>
    /// Everything the page needs on open: the hotel dropdown and the users of the
    /// hotel it opens on. One command, two result sets, one round trip.
    /// </summary>
    Task<UserListViewModel> LoadIndexAsync(string hotelId, CancellationToken cancellationToken);

    /// <summary>The users of one hotel, for when the dropdown changes.</summary>
    Task<List<UserListAccount>> LoadUsersAsync(string hotelId, CancellationToken cancellationToken);

    /// <summary>
    /// Set a new password for one account.
    ///
    /// The hotel id is NOT taken from the caller - it is read from the row itself, so
    /// a hand-made post cannot pair a hid with a hotel it does not belong to. An
    /// account whose role is 'hotel' is refused, because this page never lists one.
    /// </summary>
    Task<UserListResult> ChangePasswordAsync(
        string hid, string newPassword, UserListAudit audit, CancellationToken cancellationToken);

    /// <summary>
    /// Flip one account between ACTIVE and INACTIVE.
    ///
    /// The current status is read from the row, not from the post - the legacy page
    /// sent it in the CommandArgument, which meant the caller decided what it was
    /// flipping from.
    /// </summary>
    Task<UserListResult> ToggleStatusAsync(
        string hid, UserListAudit audit, CancellationToken cancellationToken);

    /// <summary>
    /// Writes the page's own row into ErrorLogTB, as the legacy LogException() did,
    /// with page_name still 'userlist' so existing reports keep working.
    /// </summary>
    Task<UserListResult> DeleteAsync(
        string hid, UserListAudit audit, CancellationToken cancellationToken);

    /// <summary>Fills LastActive / LastActivity from LogTB for the given rows.</summary>
    Task AttachLastActiveAsync(List<UserListAccount> users, CancellationToken cancellationToken);

    Task<UserListLogsViewModel> LoadLogsAsync(string hid, CancellationToken cancellationToken);

    Task LogErrorAsync(
        string hotelId, System.Exception error, UserListAudit audit,
        CancellationToken cancellationToken);
}
