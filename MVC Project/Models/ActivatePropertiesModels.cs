#nullable enable

using System;
using System.Collections.Generic;

namespace Orapmshms.Models;

// =====================================================================
// ActivateProperties - view models and wire shapes.
//
// Every type here carries the module name, so nothing in this file can
// collide with a type the master already has. The page itself had no
// models at all: it bound two Repeaters straight to DataTables.
// =====================================================================

/// <summary>What Index.cshtml renders. One load, then the page works client side.</summary>
public sealed class ActivatePropertiesViewModel
{
    /// <summary>Hms_accounts.role, read from the database - not from the query string.</summary>
    public bool IsSuperUser { get; set; }

    /// <summary>The page's own "Something went wrong" banner, when it has one.</summary>
    public string Message { get; set; } = string.Empty;

    public List<ActivatePropertiesRow> Properties { get; set; } = new();

    public List<ActivatePropertiesTrialRow> Trials { get; set; } = new();
}

/// <summary>One row of HotelsSignUpTB, as RepeaterProperties showed it.</summary>
public sealed class ActivatePropertiesRow
{
    public string HotelId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Address { get; set; } = string.Empty;
    public string Phone { get; set; } = string.Empty;
    public string UserName { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    public string RegistrationDate { get; set; } = string.Empty;
    public string ExpiryDate { get; set; } = string.Empty;
    public string PropertyId { get; set; } = string.Empty;
    public string StripeFee { get; set; } = string.Empty;
    public string SubscriptionType { get; set; } = string.Empty;
    public string ActiveStatus { get; set; } = string.Empty;
    public bool CheckInPolicy { get; set; }
    public bool CardPayment { get; set; }

    /// <summary>
    /// Which tab the row belongs to: "expired", "approved" or "trial".
    /// Expired wins, so the three tabs never show the same row twice.
    /// </summary>
    public string Bucket { get; set; } = "trial";
}

/// <summary>One row of TrialAccountsTB, as TrialRepeater showed it.</summary>
public sealed class ActivatePropertiesTrialRow
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string Phone { get; set; } = string.Empty;
    public string PropertyName { get; set; } = string.Empty;
    public string Country { get; set; } = string.Empty;
}

// --------------------------------------------------------------- requests

/// <summary>Every write on this page confirms the caller's own password first.</summary>
public abstract class ActivatePropertiesConfirmedRequest
{
    public string Password { get; set; } = string.Empty;
}

public sealed class ActivatePropertiesHotelRequest : ActivatePropertiesConfirmedRequest
{
    public string HotelId { get; set; } = string.Empty;

    /// <summary>HotelsSignUpTB.property_id - the Channex id, when the row has one.</summary>
    public string PropertyId { get; set; } = string.Empty;
}

public sealed class ActivatePropertiesStatusRequest : ActivatePropertiesConfirmedRequest
{
    public string HotelId { get; set; } = string.Empty;

    /// <summary>"ACTIVE" or "INACTIVE" - anything else is refused.</summary>
    public string Status { get; set; } = string.Empty;
}

public sealed class ActivatePropertiesSubscriptionRequest : ActivatePropertiesConfirmedRequest
{
    public string HotelId { get; set; } = string.Empty;

    /// <summary>hiddenMonthValue - the slider, 1..12 as the page allowed.</summary>
    public int Months { get; set; }
}

public sealed class ActivatePropertiesLinkRequest : ActivatePropertiesConfirmedRequest
{
    public string HotelId { get; set; } = string.Empty;

    /// <summary>"app" for live, "staging" for staging - the page's own two buttons.</summary>
    public string Channel { get; set; } = string.Empty;
}

public sealed class ActivatePropertiesTrialRequest : ActivatePropertiesConfirmedRequest
{
    public string Id { get; set; } = string.Empty;

    /// <summary>
    /// The one value of HotelSignUp.aspx's query string that carries nothing:
    /// "hn", the e-mail the page was loaded with.
    ///
    /// UN, UD, hd, rl and hr are NOT accepted from the caller. Every one of
    /// them is read by the signup page as identity or role, so they are all
    /// rebuilt server side in SignUpQuery from the session and from this
    /// account's own row. Do not add them back here.
    /// </summary>
    public string Hn { get; set; } = string.Empty;
}

/// <summary>A toggle or the stripe fee: no password, exactly as the page had it.</summary>
public sealed class ActivatePropertiesFieldRequest
{
    public string HotelId { get; set; } = string.Empty;

    /// <summary>"checkin", "cardpayment" or "stripefee".</summary>
    public string Field { get; set; } = string.Empty;

    public string Value { get; set; } = string.Empty;
}

// ---------------------------------------------------------------- results

/// <summary>The outcome of one action, in the page's own words.</summary>
public sealed class ActivatePropertiesActionResult
{
    public bool Ok { get; set; }
    public bool Saved { get; set; }
    public string Message { get; set; } = string.Empty;

    /// <summary>Set when the action changed a value the grid shows.</summary>
    public string HotelId { get; set; } = string.Empty;
    public string ExpiryDate { get; set; } = string.Empty;
    public string SubscriptionType { get; set; } = string.Empty;
    public string ActiveStatus { get; set; } = string.Empty;
    public string PropertyId { get; set; } = string.Empty;
    public string Bucket { get; set; } = string.Empty;

    /// <summary>The value the database now holds, echoed so the grid cannot
    /// show something the row does not contain.</summary>
    public string Value { get; set; } = string.Empty;

    /// <summary>
    /// True when the action succeeded but the operator still needs to look at
    /// something - a delete the channel manager did not confirm, say. The page
    /// shows these in the warning style rather than as a green tick.
    /// </summary>
    public bool IsWarning { get; set; }

    /// <summary>Set only by the reveal action.</summary>
    public string RevealedName { get; set; } = string.Empty;
    public string RevealedPassword { get; set; } = string.Empty;

    /// <summary>Set by Accept, which the page did with a redirect.</summary>
    public string RedirectUrl { get; set; } = string.Empty;

    public static ActivatePropertiesActionResult Refused(string message) =>
        new() { Ok = false, Saved = false, Message = message };
}

/// <summary>What the subscription dialog needs before it opens.</summary>
public sealed class ActivatePropertiesSubscriptionInfo
{
    public bool Ok { get; set; }
    public string Message { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string ExpiryDate { get; set; } = string.Empty;
    public string NewExpiryDate { get; set; } = string.Empty;

    /// <summary>
    /// The date the server will add the months to - the stored expiry, or
    /// today when that has already passed or will not parse.
    ///
    /// The dialog does its own arithmetic as the slider moves, and without
    /// this it would count from the BROWSER's today. One timezone offset, or
    /// a session left open across midnight, and the preview the user reads is
    /// a day away from the date that gets saved.
    /// </summary>
    public string FromDate { get; set; } = string.Empty;
}

// ------------------------------------------------------- channex payloads
//
// These live in Models/, not Services/: the master registers services by
// convention and chokes on a class in Services/ it cannot construct.

/// <summary>The seven HotelsSignUpTB columns the create-property call sends.</summary>
internal sealed class ActivatePropertiesChannexProperty
{
    public string Title { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string Address { get; set; } = string.Empty;
    public string Phone { get; set; } = string.Empty;
    public string City { get; set; } = string.Empty;
    public string Country { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
}

internal sealed class ActivatePropertiesCategory
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public int CountOfRooms { get; set; }
    public int Adults { get; set; }
    public int Children { get; set; }
    public int Infants { get; set; }
}

internal sealed class ActivatePropertiesPlan
{
    public string Id { get; set; } = string.Empty;
    public string PlanName { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    public string Rate { get; set; } = string.Empty;
    public string CategoryId { get; set; } = string.Empty;
}
