#nullable enable

using System.Threading;
using System.Threading.Tasks;
using Orapmshms.Models;

namespace Orapmshms.Services;

/// <summary>
/// ActivateProperties.aspx.cs, one method per thing the page did.
///
/// Every caller passes the identity the CONTROLLER resolved - this service
/// never reads the query string, the session or the signed-in user, so the
/// one place that decides who you are is the controller.
/// </summary>
public interface IActivatePropertiesService
{
    /// <summary>
    /// Hms_accounts.role for this account. The page trusted ?rl=, which the
    /// caller types; this asks the database instead.
    /// </summary>
    Task<bool> IsSuperUserAsync(string hotelId, string userId, CancellationToken ct);

    /// <summary>GetGuestInformation + GetTrialInformation, in one round trip.</summary>
    Task<ActivatePropertiesViewModel> GetPageAsync(
        string hotelId, string userId, CancellationToken ct);

    /// <summary>checksuperuserpassword - the page's own check, unchanged.</summary>
    Task<bool> ConfirmPasswordAsync(
        string hotelId, string userId, string password, CancellationToken ct);

    /// <summary>showpassword - the stored name and password of one property.</summary>
    Task<ActivatePropertiesActionResult> RevealAsync(
        string hotelId, string userId, ActivatePropertiesHotelRequest request,
        string userName, string systemUser, string ip, CancellationToken ct);

    /// <summary>UpdateStripeFee / UpdateCheckInPolicy / Updatecardpayment.</summary>
    Task<ActivatePropertiesActionResult> SetFieldAsync(
        ActivatePropertiesFieldRequest request, CancellationToken ct);

    /// <summary>subscriptionpopup - the name, the expiry and expiry + 1 month.</summary>
    Task<ActivatePropertiesSubscriptionInfo> GetSubscriptionAsync(
        string hotelId, CancellationToken ct);

    /// <summary>updatesubscription - both tables and SubscriptionLogTB, in one transaction.</summary>
    Task<ActivatePropertiesActionResult> UpdateSubscriptionAsync(
        string hotelId, string userName, string systemUser, string ip,
        ActivatePropertiesSubscriptionRequest request, CancellationToken ct);

    /// <summary>updateActivestatus / updateInActivestatus.</summary>
    Task<ActivatePropertiesActionResult> SetStatusAsync(
        string hotelId, string userName, string systemUser, string ip,
        ActivatePropertiesStatusRequest request, CancellationToken ct);

    /// <summary>DeleteProperty - only when the property is already INACTIVE.</summary>
    Task<ActivatePropertiesActionResult> DeletePropertyAsync(
        string hotelId, string userName, string systemUser, string ip,
        ActivatePropertiesHotelRequest request, CancellationToken ct);

    /// <summary>deleterequest - one row of TrialAccountsTB.</summary>
    Task<ActivatePropertiesActionResult> DeleteTrialAsync(
        ActivatePropertiesTrialRequest request, CancellationToken ct);

    /// <summary>
    /// HotelsSignUpTB.hotel_role for this hotel - the "hr" the signup redirect
    /// carries. Read here rather than accepted from the request, because the
    /// signup page treats it as the new property's role.
    /// </summary>
    Task<string> GetHotelRoleAsync(string hotelId, CancellationToken ct);

    /// <summary>OpenacceptanddeletePopup + opensignuppage - the accept redirect.</summary>
    Task<ActivatePropertiesActionResult> AcceptTrialAsync(
        ActivatePropertiesTrialRequest request, string query, CancellationToken ct);

    /// <summary>staggingchannelmanager / Livechannelmanager, then channelmanager().</summary>
    Task<ActivatePropertiesActionResult> LinkToChannelManagerAsync(
        string hotelId, string userName, string systemUser, string ip,
        ActivatePropertiesLinkRequest request, CancellationToken ct);

    /// <summary>deletefromchannelmanager.</summary>
    Task<ActivatePropertiesActionResult> UnlinkFromChannelManagerAsync(
        string hotelId, string userName, string systemUser, string ip,
        ActivatePropertiesHotelRequest request, CancellationToken ct);

    /// <summary>LogException - ErrorLogTB, best effort.</summary>
    Task LogErrorAsync(
        string hotelId, string userName, string systemUser, string ip,
        string description, CancellationToken ct);
}
