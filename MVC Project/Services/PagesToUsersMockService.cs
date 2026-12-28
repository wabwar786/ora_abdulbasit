using Orapmshms.Models;

namespace Orapmshms.Services;

/// <summary>
/// SAMPLE DATA for running Pages Allocate To Users locally when the database has no pages/users for the hotel.
/// Used ONLY when the app runs in the Development environment AND PagesToUsers:UseMockData is not false.
/// Nothing here touches the database: "Allocate Pages" is kept in memory until the app restarts.
/// Turn it off with  "PagesToUsers": { "UseMockData": false }  in appsettings.Development.json.
/// </summary>
public sealed class PagesToUsersMockService : IPagesToUsersService
{
    private static readonly object Gate = new();

    private static readonly (string Category, string Menu, string Page)[] Pages =
    {
        ("Accounts",          "Payments",              "Payments"),
        ("Accounts",          "Invoices",              "InvoiceRecieving"),
        ("Accounts",          "Expenses",              "Expenses"),
        ("Accounts",          "Ledger",                "Ledger"),

        ("Front Desk",        "Dashboard",             "Dashboard"),
        ("Front Desk",        "Reservation",           "reservation"),
        ("Front Desk",        "Reservation List",      "ReservationList"),
        ("Front Desk",        "Bulk Check-in",         "BulkCheckin"),
        ("Front Desk",        "Bulk Check-out",        "CheckinList"),
        ("Front Desk",        "Guest Details",         "CustomerDetails"),
        ("Front Desk",        "Calendar",              "Calendar"),

        ("House Keeping",     "Room Status",           "RoomStatus"),
        ("House Keeping",     "Housekeeping Tasks",    "HousekeepingTasks"),
        ("House Keeping",     "Laundry",               "Laundry"),
        ("House Keeping",     "Lost & Found",          "LostAndFound"),

        ("Inventory",         "Stock Items",           "StockItems"),
        ("Inventory",         "Purchase Order",        "PurchaseOrder"),
        ("Inventory",         "Stock In",              "StockIn"),
        ("Inventory",         "Stock Out",             "StockOut"),
        ("Inventory",         "Suppliers",             "Suppliers"),

        ("Property",          "Property Detail",       "PropertyDetail"),
        ("Property",          "Properties",            "Properties"),
        ("Property",          "Channel Manager",       "ChannelManager"),

        ("Rates Management",  "Rate Plans",            "RatePlans"),
        ("Rates Management",  "Seasonal Rates",        "SeasonalRates"),
        ("Rates Management",  "Discounts",             "Discounts"),
        ("Rates Management",  "Availability",          "Availability"),

        ("Reports",           "Daily Report",          "DailyReport"),
        ("Reports",           "Occupancy Report",      "Occupancy"),
        ("Reports",           "Revenue Report",        "RevenueReport"),
        ("Reports",           "Guest Report",          "GuestReport"),
        ("Reports",           "Night Audit",           "NightAudit"),

        ("Restaurant",        "POS",                   "home"),
        ("Restaurant",        "Kitchen Screen",        "kds"),
        ("Restaurant",        "Menu Items",            "MenuItems"),
        ("Restaurant",        "Table Booking",         "TableBooking"),

        ("Room Setting",      "Rooms",                 "Rooms"),
        ("Room Setting",      "Room Categories",       "RoomCategories"),
        ("Room Setting",      "Room Blocks",           "RoomBlocks"),
        ("Room Setting",      "Amenities",             "Amenities"),

        ("Setting",           "User Management",       "hmssignup"),
        ("Setting",           "Pages To Users",        "PagesToUsers"),
        ("Setting",           "Roles",                 "Roles"),
        ("Setting",           "Email Setting",         "EmailSetting"),
        ("Setting",           "Taxes",                 "Taxes"),

        ("User Profile",      "My Profile",            "MyProfile"),
        ("User Profile",      "Change Password",       "ChangePassword"),
        ("User Profile",      "Activity Log",          "ActivityLog")
    };

    private static readonly Dictionary<string, HashSet<string>> Allocated = new(StringComparer.Ordinal)
    {
        ["maryam"]    = new(StringComparer.Ordinal) { "Dashboard", "reservation", "BulkCheckin", "CheckinList", "CustomerDetails", "MyProfile" },
        ["ali.gul"]   = new(StringComparer.Ordinal) { "Dashboard", "RoomStatus", "HousekeepingTasks", "Laundry", "MyProfile" },
        ["hammad.hk"] = new(StringComparer.Ordinal),
        ["sara"]      = new(StringComparer.Ordinal) { "Dashboard", "home", "kds", "MenuItems", "TableBooking", "MyProfile" },
        ["accounts1"] = new(StringComparer.Ordinal) { "Dashboard", "Payments", "InvoiceRecieving", "DailyReport", "RevenueReport", "MyProfile" }
    };

    public Task<List<PagesToUsersCategory>> GetHotelPagesAsync(string hotelId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Pages
            .GroupBy(p => p.Category)
            .Select(g => new PagesToUsersCategory
            {
                Name = g.Key,
                Pages = g.Select((p, i) => new PagesToUsersPage { OrderId = i.ToString(), Category = p.Category, Menu = p.Menu, PageName = p.Page, Location = "", Icon = "" }).ToList()
            })
            .ToList());

    public Task<List<string>> GetActiveUsersAsync(string hotelId, CancellationToken cancellationToken = default)
    {
        lock (Gate) return Task.FromResult(Allocated.Keys.OrderBy(x => x, StringComparer.Ordinal).ToList());
    }

    public Task<List<string>?> GetAssignedPagesAsync(string hotelId, string userName, CancellationToken cancellationToken = default)
    {
        lock (Gate)
            return Task.FromResult(Allocated.TryGetValue((userName ?? string.Empty).Trim(), out var set) ? set.ToList() : null);
    }

    public Task<PagesToUsersResult> AllocateAsync(BulkCheckinUserContext actor, string userName, IReadOnlyCollection<string> pageNames, CancellationToken cancellationToken = default)
    {
        userName = (userName ?? string.Empty).Trim();
        if (userName.Length == 0 || userName == "0") return Task.FromResult(new PagesToUsersResult(false, "Select User and try again!"));
        lock (Gate)
        {
            if (!Allocated.ContainsKey(userName)) return Task.FromResult(new PagesToUsersResult(false, "User Does Not Exist!"));
            var valid = Pages.Select(p => p.Page).ToHashSet(StringComparer.Ordinal);
            Allocated[userName] = pageNames.Where(valid.Contains).ToHashSet(StringComparer.Ordinal);
            return Task.FromResult(new PagesToUsersResult(true, "Allocate Successfully!"));
        }
    }
}
