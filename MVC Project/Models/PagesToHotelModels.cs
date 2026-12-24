#nullable enable

using System.Collections.Generic;

namespace Orapmshms.Models;

/// <summary>
/// Everything this module puts on the wire. These live in Models/ and not in
/// Services/ on purpose: the master registers Services/ by convention and
/// chokes on a public class it cannot construct.
/// </summary>
public sealed class PagesToHotelIndexModel
{
    /// <summary>
    /// rptCategories - every row of AddMenuTB, rendered INTO the page.
    ///
    /// The Web Forms page bound these on Page_Load and kept them in view
    /// state. The module puts them in the page the same way, so the list
    /// needs no second request that could fail, be cached or be misrouted.
    /// </summary>
    public List<PagesToHotelPage> Pages { get; set; } = new();

    /// <summary>ddl_hotels and lbHotels - both were bound to one query.</summary>
    public List<PagesToHotelHotel> Hotels { get; set; } = new();

    public bool LoadFailed { get; set; }

    public string LoadMessage { get; set; } = string.Empty;
}

/// <summary>One row of AddMenuTB, with every column the allocate writes.</summary>
public sealed class PagesToHotelPage
{
    /// <summary>page_name - the key PagesToHotelsTB matches on.</summary>
    public string PageName { get; set; } = string.Empty;

    public string Menu { get; set; } = string.Empty;

    public string Category { get; set; } = string.Empty;

    public string Location { get; set; } = string.Empty;

    public string Icon { get; set; } = string.Empty;

    public string OrderId { get; set; } = string.Empty;

    public string CategoryOrder { get; set; } = string.Empty;

    /// <summary>ISNULL([show],1) - 0 is the page's "Restricted" strip.</summary>
    public int Show { get; set; }
}

/// <summary>One entry of ddl_hotels / lbHotels. The value was the email.</summary>
public sealed class PagesToHotelHotel
{
    public string Name { get; set; } = string.Empty;

    public string Email { get; set; } = string.Empty;
}

/// <summary>What the browser posts to Allocate.</summary>
public sealed class PagesToHotelAllocateRequest
{
    /// <summary>btnAllocateAll - every property, ignoring Emails.</summary>
    public bool AllHotels { get; set; }

    /// <summary>lbHotels - the selected emails, when AllHotels is false.</summary>
    public List<string>? Emails { get; set; }

    /// <summary>The ticked pages, by page_name.</summary>
    public List<string>? PageNames { get; set; }

    /// <summary>The page_names whose Support box is ticked.</summary>
    public List<string>? SupportNames { get; set; }

    // chkReplaceAll is NOT here on purpose.
    //
    // It was hidden on the page and nothing ever ticked it, so its branch -
    // DELETE every row this property has, then write - was dead code. Carried
    // over as a request property it would be a one-field JSON flag that wipes
    // a property's whole menu, or with allHotels every property's, which the
    // page's own UI could not express. If it is ever wanted it belongs behind
    // a visible control and its own confirmation.
}

/// <summary>What the browser posts to Remove.</summary>
public sealed class PagesToHotelRemoveRequest
{
    /// <summary>ddl_hotels - the preview property, and only that one.</summary>
    public string? Email { get; set; }

    public List<string>? PageNames { get; set; }
}

/// <summary>The answer to every POST.</summary>
public sealed class PagesToHotelResult
{
    public bool Ok { get; set; }

    public string Message { get; set; } = string.Empty;

    /// <summary>How many properties were actually written to.</summary>
    public int Hotels { get; set; }

    /// <summary>How many rows were written or removed.</summary>
    public int Rows { get; set; }

    public static PagesToHotelResult Success(string message, int hotels = 0, int rows = 0) =>
        new() { Ok = true, Message = message, Hotels = hotels, Rows = rows };

    public static PagesToHotelResult Failure(string message) =>
        new() { Ok = false, Message = message };
}

/// <summary>CheckedPages - what one property already has.</summary>
public sealed class PagesToHotelAllocated
{
    public string PageName { get; set; } = string.Empty;

    public bool Support { get; set; }
}

/// <summary>Who is asking, resolved from the session and the claims only.</summary>
public sealed class PagesToHotelCaller
{
    public string UserId { get; set; } = string.Empty;

    public string UserName { get; set; } = string.Empty;

    public string Ip { get; set; } = string.Empty;

    public bool IsSuperUser { get; set; }
}
