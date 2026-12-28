using System.ComponentModel.DataAnnotations;
using System.Globalization;

namespace Orapmshms.Models;

/// <summary>User Management page (ASP.NET Core port of hmssignup.aspx). Page name stays "hmssignup".</summary>
public sealed class HmssignupPageViewModel
{
    public List<HmssignupUserRow> Users { get; set; } = new();
    public List<string> Roles { get; set; } = new();
    public List<HmssignupHomePageOption> HomePages { get; set; } = new();

    /// <summary>Only the hotel's main account may change another user's password (same rule as before, now from the session).</summary>
    public bool CanChangePassword { get; set; }

    /// <summary>
    /// 15 while passwords are stored in the legacy Base64 format (same as the old text box, keeps the value inside
    /// the current Hms_accounts.[password] column); 128 once Security:UpgradeLegacyPasswords is on.
    /// </summary>
    public int PasswordMaxLength { get; set; } = 15;

    /// <summary>Shown in the delete confirmation ("Assigned hotel").</summary>
    public string HotelName { get; set; } = string.Empty;

    public bool LoadFailed { get; set; }
}

public sealed class HmssignupUserRow
{
    /// <summary>Hms_accounts.hid - the primary key. Delete / update use this, never the name.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Hms_accounts.user_id - the account's user code.</summary>
    public string UserId { get; set; } = string.Empty;

    public string FullName { get; set; } = string.Empty;
    public string UserName { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string Role { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;

    /// <summary>Another user in this hotel has the same full name (case / spaces ignored).</summary>
    public bool IsDuplicateName { get; set; }

    public bool IsActive => string.Equals(Status, "ACTIVE", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Accounts created by this page get user_id = DateTime.Now.Ticks, so the creation date can be read from it.
    /// Other formats show "—".
    /// </summary>
    public DateTime? CreatedDate =>
        long.TryParse(UserId, NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) &&
        ticks >= new DateTime(2000, 1, 1).Ticks && ticks <= new DateTime(2100, 1, 1).Ticks
            ? new DateTime(ticks)
            : null;

    public string CreatedText => CreatedDate?.ToString("dd MMM yyyy", CultureInfo.InvariantCulture) ?? "—";

    public string CreatedTimeText => CreatedDate?.ToString("hh:mm tt", CultureInfo.InvariantCulture) ?? "—";

    /// <summary>Date and time in one line, e.g. "27-08-2026 02:56 PM".</summary>
    public string CreatedDateTimeText =>
        CreatedDate?.ToString("dd-MM-yyyy hh:mm tt", CultureInfo.InvariantCulture) ?? "—";

    /// <summary>Who created the account, read from the LogTB entry this page writes. Empty when there is no entry.</summary>
    public string CreatedBy { get; set; } = string.Empty;

    public static string NameKey(string? fullName) =>
        string.Join(' ', (fullName ?? string.Empty).Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries));
}

public sealed class HmssignupHomePageOption
{
    public string PageName { get; set; } = string.Empty;
    public string Menu { get; set; } = string.Empty;
}

/// <summary>Add User (JSON body).</summary>
public sealed class HmssignupUserForm
{
    [StringLength(40, ErrorMessage = "Full name can be at most 40 characters.")]
    public string? FullName { get; set; }

    [Required(ErrorMessage = "Please fill all fields.")]
    [StringLength(40, ErrorMessage = "Username can be at most 40 characters.")]
    public string? UserName { get; set; }

    [Required(ErrorMessage = "Please fill all fields.")]
    [StringLength(50, ErrorMessage = "Email / phone can be at most 50 characters.")]
    public string? Email { get; set; }

    [Required(ErrorMessage = "Please fill all fields.")]
    [StringLength(100)]
    public string? Role { get; set; }

    [Required(ErrorMessage = "Please fill all fields.")]
    [StringLength(128, MinimumLength = 8, ErrorMessage = "Password must be at least 8 characters long.")]
    public string? Password { get; set; }

    [Required(ErrorMessage = "Please fill all fields.")]
    [Compare(nameof(Password), ErrorMessage = "Password must be same.")]
    public string? ConfirmPassword { get; set; }
}

/// <summary>Edit User = new password + role (JSON body). The user is identified by its id (hid).</summary>
public sealed class HmssignupPasswordForm
{
    [Required(ErrorMessage = "Invalid record id.")]
    public string? Id { get; set; }

    [Required(ErrorMessage = "Fill required fields.")]
    [StringLength(100)]
    public string? Role { get; set; }

    [Required(ErrorMessage = "Fill required fields.")]
    [StringLength(128, MinimumLength = 8, ErrorMessage = "Password must be at least 8 characters long.")]
    public string? Password { get; set; }

    [Required(ErrorMessage = "Fill required fields.")]
    [Compare(nameof(Password), ErrorMessage = "Password must be same.")]
    public string? ConfirmPassword { get; set; }
}

public sealed class HmssignupDeleteRequest
{
    public string? Id { get; set; }
}

public sealed class HmssignupRoleRequest
{
    public string? Role { get; set; }
    public string? HomePage { get; set; }
}

/// <summary>Result of an action. Field = which input the message belongs to ("UserName", "Email", ...), when known.</summary>
public sealed record HmssignupResult(bool Ok, string Message, string Field = "");
