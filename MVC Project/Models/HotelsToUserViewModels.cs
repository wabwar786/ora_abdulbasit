#nullable enable

using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Orapmshms.Models;

// ---------------------------------------------------------------------------
// HotelsToUser - every tunable the page has, in one place.
// Nothing here is read from the query string, so nothing here can be forged.
// ---------------------------------------------------------------------------
public static class HotelsToUserRules
{
    /// <summary>
    /// OFF by default, so the page behaves exactly like the legacy one out of the box.
    ///
    /// Turn it ON once you have decided which roles may change hotel access:
    ///     public const bool EnforceAllocateRole = true;
    /// and put those roles in AllocateRoles below. The denied screen prints the role it
    /// actually read for the signed-in account, so you can copy it straight in.
    ///
    /// Everything else about this page's security does NOT depend on this switch and is
    /// always on: the caller's identity comes from the session, never from ?UD=; the post
    /// carries an anti-forgery token; the target user and every hotel id are checked
    /// against the database before anything is written.
    /// </summary>
    public const bool EnforceAllocateRole = false;

    /// <summary>
    /// Roles allowed to press Allocate when EnforceAllocateRole is true. Compared
    /// case-insensitively and trimmed. Add the role your admin accounts actually carry,
    /// for example "SuperUser", "admin", "hotel".
    /// </summary>
    public static readonly string[] AllocateRoles = { "SuperUser" };

    /// <summary>Hms_accounts.hotel_id value that marks a row as a user account (legacy: '-1').</summary>
    public const string UserAccountHotelId = "-1";

    /// <summary>First entry of the Users dropdown, exactly as the legacy page wrote it.</summary>
    public const string UsersSelectCaption = "--Select User--";

    /// <summary>Value of that first entry, exactly as the legacy page wrote it.</summary>
    public const string UsersSelectValue = "0";

    /// <summary>Page name written to ErrorLogTB. The legacy file wrote "PagesToHotel" by mistake.</summary>
    public const string LogPageName = "HotelsToUser";

    /// <summary>Set on every command so a blocked table can never hang a worker thread.</summary>
    public const int CommandTimeoutSeconds = 30;

    /// <summary>Refuse an allocate payload larger than this. Guards against a crafted post.</summary>
    public const int MaxHotelsPerAllocate = 5000;

    /// <summary>Longest id this page will even look at, before it reaches SQL.</summary>
    public const int MaxIdLength = 200;
}

/// <summary>
/// Whether the signed-in account may press Allocate. Unknown is 0 on purpose: a model
/// that is built without the check ever running must come out closed, not open.
/// </summary>
public enum HotelsToUserAllocatePermission
{
    Unknown = 0,
    Denied = 1,
    Allowed = 2
}

/// <summary>One row of the Users dropdown (legacy ddl_hotels).</summary>
public sealed class HotelsToUserAccount
{
    [JsonPropertyName("userId")]
    public string UserId { get; set; } = string.Empty;

    [JsonPropertyName("userName")]
    public string UserName { get; set; } = string.Empty;

    [JsonPropertyName("email")]
    public string Email { get; set; } = string.Empty;

    [JsonPropertyName("hotelName")]
    public string HotelName { get; set; } = string.Empty;

    /// <summary>
    /// How many rows this account already has in UserHotelAccess. The grid never
    /// pre-ticks anything, so this is what the confirm step uses to say out loud how
    /// many hotels an Allocate is about to replace.
    /// </summary>
    [JsonPropertyName("have")]
    public int CurrentHotelCount { get; set; }
}

/// <summary>One hotel card (legacy RoomsRepeater over HotelsSignUpTB).</summary>
public sealed class HotelsToUserHotel
{
    [JsonPropertyName("id")]
    public string HotelId { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;
}

/// <summary>Everything Index.cshtml renders.</summary>
public sealed class HotelsToUserPageViewModel
{
    public List<HotelsToUserAccount> Users { get; set; } = new();

    public List<HotelsToUserHotel> Hotels { get; set; } = new();

    /// <summary>Non-empty when the page could not load; the view then shows only this.</summary>
    public string LoadError { get; set; } = string.Empty;

    public HotelsToUserAllocatePermission Permission { get; set; }
        = HotelsToUserAllocatePermission.Unknown;

    /// <summary>The role actually read for the signed-in account, for the denied screen.</summary>
    public string CurrentRole { get; set; } = string.Empty;

    public string CurrentHotelId { get; set; } = string.Empty;

    public string CurrentUserId { get; set; } = string.Empty;

    public string CurrentUserName { get; set; } = string.Empty;

    public bool CanAllocate => Permission == HotelsToUserAllocatePermission.Allowed;

    /// <summary>
    /// The header the anti-forgery token must be sent under on the POST. NULL means the
    /// host refused header tokens (AntiforgeryOptions.HeaderName = null), in which case a
    /// JSON post can never pass the check and Allocate is switched off with a message.
    /// </summary>
    public string? AntiforgeryHeaderName { get; set; } = "RequestVerificationToken";

    /// <summary>The name @Html.AntiForgeryToken() gave the hidden input.</summary>
    public string AntiforgeryFieldName { get; set; } = "__RequestVerificationToken";

    /// <summary>Set when the host's configuration, not the user's role, blocks Allocate.</summary>
    public string ConfigError { get; set; } = string.Empty;
}

/// <summary>Body of POST /HotelsToUser/Allocate.</summary>
public sealed class HotelsToUserAllocateRequest
{
    [JsonPropertyName("userId")]
    public string UserId { get; set; } = string.Empty;

    [JsonPropertyName("hotelIds")]
    public List<string> HotelIds { get; set; } = new();
}

/// <summary>Answer of POST /HotelsToUser/Allocate.</summary>
public sealed class HotelsToUserAllocateResult
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;

    [JsonPropertyName("count")]
    public int Count { get; set; }
}
