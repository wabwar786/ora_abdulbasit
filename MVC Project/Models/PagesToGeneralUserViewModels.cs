#nullable enable

using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Orapmshms.Models;

/// <summary>
/// PagesToGeneralUser - the switches the senior may want to change, in one place.
/// Every one of them is explained in HANDOVER.txt; none of them needs a code change
/// anywhere else in the module.
/// </summary>
public static class PagesToGeneralUserOptions
{
    /// <summary>
    /// HANDOVER point 2. The legacy page gated on a role it read from ?rl= as base64,
    /// which any caller could forge. The role is now read from Hms_accounts on the
    /// server, but the gate ships OFF so nobody is locked out of their own page on day
    /// one. Set to true and the page refuses to allocate or remove for any role that is
    /// not in AllocateRoles.
    /// </summary>
    public static readonly bool EnforceAllocateRole = false;

    /// <summary>Roles allowed to allocate / remove when EnforceAllocateRole is true. Compared case-insensitively.</summary>
    public static readonly string[] AllocateRoles = { "SuperUser" };

    /// <summary>
    /// HANDOVER point 4. chkReplaceAll sat inside a display:none div on the legacy page,
    /// so it was always false and the DELETE-everything branch was unreachable. It stays
    /// unreachable here. Set to true only if you also want the control on screen - say so
    /// and I will add it with a confirmation step.
    /// </summary>
    public static readonly bool AllowReplaceAll = false;

    /// <summary>
    /// HANDOVER point 3. The legacy page used THREE different definitions of "general
    /// user" - the dropdown read hotel_id = '-1', "allocate to all" read
    /// ISNULL(hotel_id,0)=0, and the per-user lookup read ISNULL(hotel_id,0)='-1'.
    /// All three now use this one value, so "allocate to all users" hits exactly the
    /// accounts the page lists and nothing else.
    /// </summary>
    public const string GeneralUserHotelId = "-1";

    /// <summary>
    /// HANDOVER point 6. The legacy page defined InsertLog but never called it on this
    /// page, so allocations to every general user in the system left no trace at all.
    /// Set to false to go back to writing nothing.
    /// </summary>
    public static readonly bool WriteAuditLog = true;

    /// <summary>
    /// HANDOVER point 5. cb_support was inside a display:none block, so every re-allocate
    /// silently wrote support = 0 over whatever was there. With this true an existing row
    /// keeps the support value it already has; a brand new row still gets 0, exactly as
    /// before.
    /// </summary>
    public static readonly bool PreserveSupportOnUpdate = true;

    /// <summary>Longest value written into the audit ipAddress column.</summary>
    public const int MaxIpLength = 45;

    /// <summary>Page names sent in one statement. Keeps the parameter count well under SQL Server's 2100.</summary>
    public const int BatchSize = 300;

    /// <summary>Longest page name or user id accepted from the browser.</summary>
    public const int MaxKeyLength = 256;

    /// <summary>Size used for every parameter that sits in a WHERE, a JOIN or an IN list.</summary>
    public const int KeySize = 450;

    /// <summary>Most page names, and most user ids, one request may carry.</summary>
    public const int MaxRequestItems = 2000;
}

/// <summary>Three states, so "not checked yet" can never be mistaken for "allowed".</summary>
public enum PagesToGeneralUserPermission
{
    Unknown = 0,
    Denied = 1,
    Allowed = 2
}

/// <summary>One row of AddMenuTB, as the page list shows it.</summary>
public sealed class PagesToGeneralUserPageRow
{
    [JsonPropertyName("menu")] public string Menu { get; set; } = string.Empty;
    [JsonPropertyName("page")] public string PageName { get; set; } = string.Empty;
    [JsonPropertyName("cat")] public string Category { get; set; } = string.Empty;
    [JsonPropertyName("loc")] public string Location { get; set; } = string.Empty;

    /// <summary>AddMenuTB.show - "0" means the page is restricted. Drives the red dot.</summary>
    [JsonPropertyName("show")] public string Show { get; set; } = string.Empty;
}

/// <summary>One Hms_accounts row from the general-user population.</summary>
public sealed class PagesToGeneralUserAccount
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("name")] public string Display { get; set; } = string.Empty;
    [JsonPropertyName("sub")] public string Sub { get; set; } = string.Empty;

    // never serialised to the page - only used to fill the audit columns on a write
    [JsonIgnore] public string Email { get; set; } = string.Empty;
    [JsonIgnore] public string Username { get; set; } = string.Empty;
    [JsonIgnore] public string FullName { get; set; } = string.Empty;
    [JsonIgnore] public string Role { get; set; } = string.Empty;
}

/// <summary>Who is making the change - filled on the server, never from the query string.</summary>
public sealed class PagesToGeneralUserAudit
{
    public string UserId { get; set; } = string.Empty;
    public string UserName { get; set; } = string.Empty;
    public string HotelId { get; set; } = "0";
    public string SystemName { get; set; } = string.Empty;
    public string Ip { get; set; } = string.Empty;
}

/// <summary>What an allocate or a remove did.</summary>
public sealed class PagesToGeneralUserResult
{
    [JsonPropertyName("ok")] public bool Ok { get; set; }
    [JsonPropertyName("message")] public string Message { get; set; } = string.Empty;

    /// <summary>Users actually written to - a requested id outside the general-user population is skipped.</summary>
    [JsonPropertyName("users")] public int Users { get; set; }

    /// <summary>Distinct pages written per user.</summary>
    [JsonPropertyName("pages")] public int Pages { get; set; }

    /// <summary>Requested user ids that were not written - not a general user, or the write failed.</summary>
    [JsonPropertyName("skipped")] public int Skipped { get; set; }

    /// <summary>Users whose own transaction failed and was rolled back. The others still went through.</summary>
    [JsonPropertyName("failed")] public int Failed { get; set; }

    /// <summary>Set after a remove / allocate so the page can refresh the preview ticks without a second round trip.</summary>
    [JsonPropertyName("allocated")] public List<string>? Allocated { get; set; }
}

/// <summary>Body of POST /pagestogeneraluser/allocate.</summary>
public sealed class PagesToGeneralUserAllocateRequest
{
    public List<string>? Pages { get; set; }
    public List<string>? Users { get; set; }
    public bool AllUsers { get; set; }
}

/// <summary>Body of POST /pagestogeneraluser/remove.</summary>
public sealed class PagesToGeneralUserRemoveRequest
{
    public string? UserId { get; set; }
    public List<string>? Pages { get; set; }
}

/// <summary>Everything Index.cshtml renders.</summary>
public sealed class PagesToGeneralUserPageViewModel
{
    public List<PagesToGeneralUserPageRow> Pages { get; set; } = new();
    public List<PagesToGeneralUserAccount> Users { get; set; } = new();

    public PagesToGeneralUserPermission Permission { get; set; } = PagesToGeneralUserPermission.Unknown;

    /// <summary>The role the server actually read, so a refused user can be told which word to add to AllocateRoles.</summary>
    public string RoleRead { get; set; } = string.Empty;

    /// <summary>Set when the page cannot be used at all - a failed load, or antiforgery configured to refuse header tokens.</summary>
    public string ConfigError { get; set; } = string.Empty;

    /// <summary>A non-fatal note shown in an amber strip above the list.</summary>
    public string Notice { get; set; } = string.Empty;

    public string AntiforgeryHeaderName { get; set; } = string.Empty;
    public string AntiforgeryFieldName { get; set; } = string.Empty;
    public string AntiforgeryToken { get; set; } = string.Empty;

    public bool CanEdit => Permission == PagesToGeneralUserPermission.Allowed && ConfigError.Length == 0;

    /// <summary>
    /// Distinct page_name values, not the AddMenuTB row count. Two menu entries can point
    /// at the same page and PagesToGeneralUsersTB is keyed on page_name, so the two rows
    /// are one permission - and the first paint must show the number the script will.
    /// </summary>
    public int DistinctPageCount
    {
        get
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in Pages) { seen.Add(row.PageName); }
            return seen.Count;
        }
    }
}
