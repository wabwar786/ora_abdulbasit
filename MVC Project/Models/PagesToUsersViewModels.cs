namespace Orapmshms.Models;

/// <summary>Pages Allocate To Users (ASP.NET Core port of PagesToUsers.aspx).</summary>
public sealed class PagesToUsersPageViewModel
{
    public List<string> Users { get; set; } = new();
    public List<PagesToUsersCategory> Categories { get; set; } = new();

    /// <summary>User chosen in the drop-down (username), or empty.</summary>
    public string SelectedUser { get; set; } = string.Empty;

    /// <summary>page_name values already allocated to the selected user (ticked on load).</summary>
    public HashSet<string> AssignedPages { get; set; } = new(StringComparer.Ordinal);

    public string Message { get; set; } = string.Empty;
    public bool MessageIsError { get; set; }
    public bool LoadFailed { get; set; }
}

public sealed class PagesToUsersCategory
{
    public string Name { get; set; } = string.Empty;
    public List<PagesToUsersPage> Pages { get; set; } = new();
}

/// <summary>One row of PagesToHotelsTB for this hotel.</summary>
public sealed class PagesToUsersPage
{
    public string OrderId { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public string Menu { get; set; } = string.Empty;
    public string Location { get; set; } = string.Empty;
    public string PageName { get; set; } = string.Empty;
    public string Icon { get; set; } = string.Empty;

    public bool IsRestaurant => Category == "Restaurant";
}

public sealed record PagesToUsersResult(bool Ok, string Message);
