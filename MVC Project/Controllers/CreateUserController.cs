#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;              // required for Session.GetString
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orapmshms.Models;
using Orapmshms.Services;

namespace Orapmshms.Controllers;

/// <summary>
/// CreateUser - replaces CreateUser.aspx.
///
/// This page creates logins. The legacy one:
///   * stored passwords as base64 and wrote the PLAINTEXT password into LogTB,
///   * took the caller's identity and hotel from ?UN= ?UD= ?hd= as base64, with no null
///     check, so a visit without them threw before the page could render,
///   * gated the password change on ?rl= decoding to "hotel", which anyone could forge,
///   * deleted and toggled on hid alone - no hotel, no role check,
///   * never called Page.IsValid, so the password-strength validator was bypassed by any
///     crafted post.
///
/// None of that survives. Identity comes from the session, then the signed-in principal;
/// the password rule is enforced on the SERVER; [Authorize] and an anti-forgery token are
/// on every action; and the browser sends only field values that are checked against the
/// database before they are used.
///
/// The service is resolved from the container when the host registers it and constructed
/// here when it does not, so Program.cs needs no change.
/// </summary>
[Authorize]
[Route("createuser")]
public sealed class CreateUserController : Controller
{
    private readonly ICreateUserService _service;
    private readonly IHotelsToUserService _hotels;          // the user's hotels (was Hotels to User)
    private readonly IHotelsPermissionsService _actions;    // each page's actions, for User Access
    private readonly IPagesToGeneralUserService _pages;         // a new user's Change Property page
    private readonly ISuperActionPermissionsService? _permissions; // ...and its "open hotel" action
    private readonly IConfiguration _configuration;
    private readonly string[] _permissionAdminRoles;
    private readonly IAntiforgery? _antiforgery;
    private readonly AntiforgeryOptions? _antiforgeryOptions;
    private readonly ILogger<CreateUserController> _logger;

    public CreateUserController(
        IConfiguration configuration,
        ILoggerFactory loggerFactory,
        IServiceProvider services)
    {
        if (configuration == null) { throw new ArgumentNullException(nameof(configuration)); }
        if (loggerFactory == null) { throw new ArgumentNullException(nameof(loggerFactory)); }
        if (services == null) { throw new ArgumentNullException(nameof(services)); }

        _logger = loggerFactory.CreateLogger<CreateUserController>();

        _service = services.GetService<ICreateUserService>()
                   ?? new CreateUserService(configuration, loggerFactory.CreateLogger<CreateUserService>());

        _hotels = services.GetService<IHotelsToUserService>()
                  ?? new HotelsToUserService(configuration, loggerFactory.CreateLogger<HotelsToUserService>());

        _actions = services.GetService<IHotelsPermissionsService>()
                   ?? new HotelsPermissionsService(configuration, loggerFactory.CreateLogger<HotelsPermissionsService>());

        _pages = services.GetService<IPagesToGeneralUserService>()
                 ?? new PagesToGeneralUserService(configuration, loggerFactory.CreateLogger<PagesToGeneralUserService>());

        // from the container when the host registers it; otherwise built when it is first
        // needed - its constructor refuses a missing connection string, and that must never
        // stop this page from opening
        _permissions = services.GetService<ISuperActionPermissionsService>();
        _configuration = configuration;

        // the same optional setting Super Action Permissions reads for its own scope
        _permissionAdminRoles = configuration
            .GetSection("SuperActionPermissions:AdminRoles")
            .GetChildren()
            .Select(c => (c.Value ?? string.Empty).Trim())
            .Where(v => v.Length > 0)
            .ToArray();

        _antiforgery = services.GetService<IAntiforgery>();
        _antiforgeryOptions = services.GetService<IOptions<AntiforgeryOptions>>()?.Value;
    }

    // ------------------------------------------------------------------ identity

    private string Session(string key)
    {
        // ASP.NET Core session keys are CASE SENSITIVE, unlike classic HttpSessionState.
        try { return HttpContext?.Session?.GetString(key) ?? string.Empty; }
        catch (InvalidOperationException) { return string.Empty; }   // session not configured
    }

    private static string First(params string?[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate)) { return candidate.Trim(); }
        }
        return string.Empty;
    }

    /// <summary>Session, then the signed-in principal. NEVER the query string.</summary>
    private string UserId()
    {
        var fromSession = First(Session("UserId"), Session("user_id"), Session("userid"), Session("UserID"));
        if (fromSession.Length > 0) { return fromSession; }

        return First(
            User?.FindFirst(ClaimTypes.NameIdentifier)?.Value,
            User?.FindFirst("sub")?.Value,
            User?.Identity?.Name);
    }

    /// <summary>Session, then the signed-in principal. NEVER ?UN=.</summary>
    private string UserName()
    {
        var fromSession = First(Session("UserName"), Session("username"), Session("Username"));
        if (fromSession.Length > 0) { return fromSession; }

        return First(User?.Identity?.Name, User?.FindFirst(ClaimTypes.Name)?.Value);
    }

    /// <summary>
    /// Session, then ?hd= as base64 - and only when it parses as a number. This one value
    /// is still honoured from the query string because it only labels the audit row and
    /// existing menu links carry it.
    /// </summary>
    private string HotelId()
    {
        var fromSession = First(Session("hotel"), Session("HotelId"), Session("hotel_id"));
        if (fromSession.Length > 0) { return fromSession; }

        var encoded = Request?.Query["hd"].ToString() ?? string.Empty;
        if (encoded.Length == 0) { return "0"; }

        try
        {
            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(encoded)).Trim();
            return long.TryParse(decoded, NumberStyles.Integer, CultureInfo.InvariantCulture, out _) ? decoded : "0";
        }
        catch (FormatException) { return "0"; }
        catch (ArgumentException) { return "0"; }
    }

    private string ClientIp()
    {
        // NOT X-Forwarded-For. The legacy helper read that header, which the caller sets -
        // though it never actually reached the database, because every ipAddress column
        // was given the literal string "ip". If the app is behind a proxy, configure
        // ForwardedHeaders in the host and RemoteIpAddress becomes the real address.
        var ip = HttpContext?.Connection?.RemoteIpAddress?.ToString() ?? string.Empty;
        if (ip.Length > CreateUserOptions.MaxIpLength)
        {
            ip = ip.Substring(0, CreateUserOptions.MaxIpLength);
        }
        return ip;
    }

    private string _selfHid = string.Empty;
    private string _selfHotel = string.Empty;
    private bool _selfLoaded;

    /// <summary>
    /// The caller's own hid and hotel, read once per request from Hms_accounts. The page
    /// posts to a bare URL, so ?hd= is not there on a write: without this every audit row
    /// for a login change would be stamped hotel_id = "0".
    /// </summary>
    private async Task LoadSelfAsync(CancellationToken ct)
    {
        if (_selfLoaded) { return; }
        _selfLoaded = true;

        var id = UserId();
        var name = UserName();

        var self = await _service.GetSelfAsync(id.Length > 0 ? id : name, ct).ConfigureAwait(false);
        if (self.Hid.Length == 0 && name.Length > 0 && !string.Equals(name, id, StringComparison.Ordinal))
        {
            self = await _service.GetSelfAsync(name, ct).ConfigureAwait(false);
        }

        _selfHid = self.Hid;
        _selfHotel = self.HotelId;
    }

    private CreateUserAudit Audit()
    {
        var hotel = _selfHotel.Length > 0 ? _selfHotel : HotelId();

        return new CreateUserAudit
        {
            UserId = UserId(),
            UserName = UserName(),
            HotelId = hotel,
            SystemName = Environment.MachineName,
            Ip = ClientIp()
        };
    }

    // ------------------------------------------------------------------ gate

    private async Task<(CreateUserPermission Permission, string RoleRead)> GateAsync(CancellationToken ct)
    {
        if (!CreateUserOptions.EnforceManageRole)
        {
            return (CreateUserPermission.Allowed, string.Empty);
        }

        var id = UserId();
        if (id.Length == 0)
        {
            _logger.LogWarning("CreateUser: no caller id in the session or the principal.");
            return (CreateUserPermission.Unknown, string.Empty);
        }

        var role = await _service.GetRoleAsync(id, ct).ConfigureAwait(false);
        if (role == null)
        {
            _logger.LogWarning("CreateUser: no Hms_accounts row for caller id {UserId}.", id);
            return (CreateUserPermission.Unknown, string.Empty);
        }

        var allowed = CreateUserOptions.ManageRoles
            .Any(r => string.Equals(r, role, StringComparison.OrdinalIgnoreCase));

        return (allowed ? CreateUserPermission.Allowed : CreateUserPermission.Denied, role);
    }

    private static string DeniedMessage((CreateUserPermission Permission, string RoleRead) gate)
    {
        if (gate.Permission == CreateUserPermission.Unknown)
        {
            return "Your account role could not be confirmed, so nothing was changed.";
        }

        return "Managing users is switched off for your account. Your role is "
             + (gate.RoleRead.Length > 0 ? gate.RoleRead : "(empty)")
             + ", which is not allowed to change logins.";
    }

    // ------------------------------------------------------------------ page

    [HttpGet("")]
    [HttpGet("index")]
    public async Task<IActionResult> Index(string? tab, string? userId, CancellationToken ct)
    {
        var model = new CreateUserPageViewModel();

        // ?userId= opens User Access on that general user (the grid's name / username links)
        var focus = (userId ?? string.Empty).Trim();
        model.FocusUserId = focus.Length <= HotelsToUserRules.MaxIdLength ? focus : string.Empty;
        model.Tab = string.IsNullOrWhiteSpace(tab) && model.FocusUserId.Length > 0
            ? CreateUserTabs.Access
            : CreateUserTabs.Normalize(tab);

        try
        {
            var gate = await GateAsync(ct).ConfigureAwait(false);
            model.Permission = gate.Permission;
            model.RoleRead = gate.RoleRead;

            // sequential, not Task.WhenAll: three parallel reads open three pooled
            // connections per page load, and if two of them threw the second exception
            // would never be observed
            await LoadSelfAsync(ct).ConfigureAwait(false);
            model.Rows = await _service.GetUsersAsync(ct).ConfigureAwait(false);
            model.Roles = await _service.GetRolesAsync(_selfHotel, ct).ConfigureAwait(false);
            model.Pages = await _service.GetPagesAsync(ct).ConfigureAwait(false);

            // the hotels (was Hotels to User). On failure the form hides the hotel field
            // and every save leaves the hotels untouched.
            try
            {
                model.Hotels = await _hotels.GetHotelsAsync(ct).ConfigureAwait(false);
                if (!await AttachHotelsAsync(model.Rows, ct).ConfigureAwait(false))
                {
                    model.Hotels = new List<HotelsToUserHotel>();
                    model.HotelsMessage = "The users' hotels could not be read, so hotels cannot be changed right now.";
                }
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "CreateUser: the hotel list could not be read.");
                model.Hotels = new List<HotelsToUserHotel>();
                model.HotelsMessage = "The hotel list could not be read, so hotels cannot be changed right now.";
            }

            if (model.Roles.Count == 0)
            {
                model.Notice = "No roles were found, so a user cannot be created yet. "
                             + "Add one with the + button in the Add User form.";
            }

            ApplyAntiforgery(model);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            _logger.LogInformation("CreateUser: the request was cancelled while the page was loading.");
            return new EmptyResult();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "CreateUser: the page failed to load.");
            await _service.LogExceptionAsync(ex.Message, Audit(), CancellationToken.None).ConfigureAwait(false);
            model.ConfigError = "Something went wrong. Please try again later.";
        }

        model.Access = await BuildAccessAsync(ct).ConfigureAwait(false);

        // All Users (was /UserList) - built by its own controller, same code as before.
        var userList = ActivatorUtilities.CreateInstance<UserListController>(HttpContext.RequestServices);
        userList.ControllerContext = ControllerContext;
        model.AllUsers = await userList.BuildPageModelAsync(ct).ConfigureAwait(false);

        return View(model);
    }

    /// <summary>
    /// Puts each user's hotels on the grid rows. False when UserHotelAccess could not be
    /// read - the rows then carry null, which tells the form to leave hotels alone.
    /// </summary>
    private async Task<bool> AttachHotelsAsync(List<CreateUserRow>? rows, CancellationToken ct)
    {
        if (rows == null || rows.Count == 0) { return true; }

        try
        {
            var access = await _hotels.GetAccessAsync(ct).ConfigureAwait(false);
            foreach (var row in rows)
            {
                row.Hotels = row.UserId.Length > 0 && access.TryGetValue(row.UserId, out var list)
                    ? list
                    : new List<string>();
            }
            return true;
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "CreateUser: the users' hotels could not be read.");
            foreach (var row in rows) { row.Hotels = null; }
            return false;
        }
    }

    /// <summary>
    /// The User Access tab: the Pages to General User page model (same gate, same pages,
    /// same users) plus each page's actions from PageActionsTB.
    /// </summary>
    private async Task<CreateUserAccessViewModel> BuildAccessAsync(CancellationToken ct)
    {
        var access = new CreateUserAccessViewModel();

        var pagesController = ActivatorUtilities.CreateInstance<PagesToGeneralUserController>(HttpContext.RequestServices);
        pagesController.ControllerContext = ControllerContext;

        var pages = await pagesController.BuildPageModelAsync(ct).ConfigureAwait(false);

        access.Pages = pages.Pages;
        access.Users = pages.Users;
        access.CanAllocate = pages.Permission == PagesToGeneralUserPermission.Allowed && pages.ConfigError.Length == 0;
        access.Message = pages.ConfigError.Length > 0
            ? pages.ConfigError
            : pages.Permission == PagesToGeneralUserPermission.Allowed
                ? pages.Notice
                : "Your account is not allowed to change user access.";

        try
        {
            access.Actions = await _actions.GetPageActionsAsync(ct).ConfigureAwait(false);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "CreateUser: the page actions could not be read.");
            access.ActionsMessage = "The actions on each page could not be loaded. Pages can still be allocated.";
        }

        return access;
    }

    private void ApplyAntiforgery(CreateUserPageViewModel model)
    {
        var headerName = _antiforgeryOptions?.HeaderName;
        var fieldName = _antiforgeryOptions?.FormFieldName ?? "__RequestVerificationToken";

        if (string.IsNullOrEmpty(headerName))
        {
            model.ConfigError = "This page cannot save because the application is configured to "
                              + "refuse anti-forgery tokens sent in a header "
                              + "(AntiforgeryOptions.HeaderName is null).";
            return;
        }

        model.AntiforgeryHeaderName = headerName;
        model.AntiforgeryFieldName = fieldName;

        if (_antiforgery != null && HttpContext != null)
        {
            model.AntiforgeryToken = _antiforgery.GetAndStoreTokens(HttpContext).RequestToken ?? string.Empty;
        }
    }

    // ------------------------------------------------------------------ writes

    /// <summary>Everything a write action shares: the gate, the try/catch and the fresh grid.</summary>
    private async Task<IActionResult> RunAsync(Func<CreateUserAudit, Task<CreateUserResult>> work,
                                               bool withRoles, CancellationToken ct)
    {
        try
        {
            var gate = await GateAsync(ct).ConfigureAwait(false);
            if (gate.Permission != CreateUserPermission.Allowed)
            {
                return Json(new CreateUserResult { Ok = false, Message = DeniedMessage(gate) });
            }

            await LoadSelfAsync(ct).ConfigureAwait(false);

            var audit = Audit();
            var result = await work(audit).ConfigureAwait(false);

            if (result.Ok)
            {
                // the page never guesses what the database now holds - it is told
                result.Rows = await _service.GetUsersAsync(ct).ConfigureAwait(false);
                await AttachHotelsAsync(result.Rows, ct).ConfigureAwait(false);
                if (withRoles) { result.Roles = await _service.GetRolesAsync(_selfHotel, ct).ConfigureAwait(false); }
            }

            return Json(result);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            _logger.LogWarning("CreateUser: a write was cancelled by the client; its transaction was rolled back.");
            return new EmptyResult();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "CreateUser: a write failed.");
            await _service.LogExceptionAsync(ex.Message, Audit(), CancellationToken.None).ConfigureAwait(false);
            return Json(new CreateUserResult { Ok = false, Message = "Something went wrong. Please try again later." });
        }
    }

    [HttpPost("save")]
    [ValidateAntiForgeryToken]
    public Task<IActionResult> Save([FromBody] CreateUserSaveRequest? request, CancellationToken ct)
    {
        return RunAsync(async audit =>
        {
            if (request == null) { return Bad("Nothing was sent.", string.Empty); }

            var hid = (request.Hid ?? string.Empty).Trim();
            var isNew = hid.Length == 0;

            var userName = (request.UserName ?? string.Empty).Trim();
            var email = (request.Email ?? string.Empty).Trim();
            var role = (request.Role ?? string.Empty).Trim();
            var fullName = (request.FullName ?? string.Empty).Trim();
            var password = request.Password ?? string.Empty;
            var confirm = request.ConfirmPassword ?? string.Empty;

            if (userName.Length == 0) { return Bad("Username is required.", "UserName"); }
            if (userName.Length > CreateUserOptions.MaxUserNameLength) { return Bad("Username is too long.", "UserName"); }
            if (email.Length == 0) { return Bad("Email or phone is required.", "Email"); }
            if (email.Length > CreateUserOptions.MaxEmailLength) { return Bad("Email is too long.", "Email"); }
            if (fullName.Length > CreateUserOptions.MaxFullNameLength) { return Bad("Full name is too long.", "FullName"); }
            if (role.Length == 0) { return Bad("Choose a role.", "Role"); }
            if (role.Length > CreateUserOptions.MaxRoleLength) { return Bad("That role name is too long.", "Role"); }
            if (string.Equals(role, CreateUserOptions.HiddenRole, StringComparison.OrdinalIgnoreCase))
            {
                return Bad("That role cannot be assigned from this page.", "Role");
            }
            if (!isNew && !CreateUserService.IsValidId(hid)) { return Bad("That user no longer exists.", string.Empty); }

            // a caller must not change their own role and lock themselves out
            if (!isNew && _selfHid.Length > 0 && string.Equals(hid, _selfHid, StringComparison.Ordinal)
                && CreateUserOptions.EnforceManageRole)
            {
                var mine = await _service.GetRoleAsync(UserId().Length > 0 ? UserId() : UserName(), ct).ConfigureAwait(false);
                if (mine != null && !string.Equals(mine, role, StringComparison.OrdinalIgnoreCase))
                {
                    return Bad("You cannot change the role of the account you are signed in with.", "Role");
                }
            }

            // on a new user a password is required; on an edit a blank one keeps the
            // current password, exactly as the form says
            var needsPassword = isNew || password.Length > 0 || confirm.Length > 0;
            if (needsPassword)
            {
                if (password.Length == 0) { return Bad("Password is required.", "Password"); }
                if (password.Length > CreateUserOptions.MaxPasswordAccepted) { return Bad("Password is too long.", "Password"); }
                if (password != confirm) { return Bad("Passwords do not match.", "ConfirmPassword"); }

                // the legacy page NEVER checked Page.IsValid, so this rule only ever ran
                // in the browser and a crafted post walked straight past it
                if (!CreateUserService.PasswordIsStrong(password))
                {
                    return Bad("Password must be at least 8 characters and include a letter, a number and a symbol.", "Password");
                }
            }

            // the hotels (was Hotels to User): null = leave them; a list replaces them
            List<string>? hotelIds = null;
            if (request.Hotels != null)
            {
                hotelIds = request.Hotels
                    .Where(h => !string.IsNullOrWhiteSpace(h))
                    .Select(h => h.Trim())
                    .Where(h => h.Length <= HotelsToUserRules.MaxIdLength)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (hotelIds.Count == 0) { return Bad("Pick at least one hotel.", "Hotels"); }
                if (hotelIds.Count > HotelsToUserRules.MaxHotelsPerAllocate)
                {
                    return Bad("That is more hotels than one save can carry.", "Hotels");
                }
            }

            request.Hid = hid;
            request.UserName = userName;
            request.Email = email;
            request.Role = role;
            request.FullName = fullName;

            var saved = isNew
                ? await _service.CreateAsync(request, audit, ct).ConfigureAwait(false)
                : await _service.UpdateAsync(request, audit, ct).ConfigureAwait(false);

            if (saved.Ok && hotelIds != null)
            {
                saved.Warning = await SaveHotelsAsync(isNew, hid, userName, hotelIds, ct).ConfigureAwait(false);
            }

            // a NEW user starts with Change Property and its "open hotel" permission, so the
            // hotels given above can be opened straight away
            if (saved.Ok && isNew)
            {
                var given = await GiveChangePropertyAsync(userName, audit, ct).ConfigureAwait(false);
                saved.AutoOk = given.Ok;
                saved.Auto = given.Message;
            }

            return saved;
        }, false, ct);
    }

    /// <summary>
    /// Writes the user's hotels exactly as Hotels to User's Allocate did (same service,
    /// same rule, same log line). Runs after the user row is saved; returns a warning
    /// for the page when the hotels could not be written, or an empty string.
    /// </summary>
    private async Task<string> SaveHotelsAsync(bool isNew, string hid, string userName,
                                               List<string> hotelIds, CancellationToken ct)
    {
        const string notSaved = "The user was saved, but its hotels were not. Open the user and save again.";

        try
        {
            if (HotelsToUserRules.EnforceAllocateRole)
            {
                var role = await _hotels.GetRoleAsync(UserId(), ct).ConfigureAwait(false);
                var mayAllocate = role != null && HotelsToUserRules.AllocateRoles.Any(
                    r => string.Equals(r.Trim(), role.Trim(), StringComparison.OrdinalIgnoreCase));
                if (!mayAllocate)
                {
                    return "The user was saved. Your account is not allowed to change hotels.";
                }
            }

            // the user_id the hotels hang on - read back, never taken from the page
            var rows = await _service.GetUsersAsync(ct).ConfigureAwait(false);
            var row = isNew
                ? rows.FirstOrDefault(r => string.Equals(r.UserName, userName, StringComparison.OrdinalIgnoreCase))
                : rows.FirstOrDefault(r => string.Equals(r.Hid, hid, StringComparison.Ordinal));

            var targetId = row?.UserId ?? string.Empty;
            if (targetId.Length == 0 || !await _hotels.IsAllocatableUserAsync(targetId, ct).ConfigureAwait(false))
            {
                return notSaved;
            }

            var written = await _hotels.AllocateAsync(targetId, hotelIds, ct).ConfigureAwait(false);
            if (written == 0)
            {
                return "The user was saved, but none of those hotels exist any more. Reload the page.";
            }

            await _hotels.WriteLogAsync(
                HotelId(),
                UserName(),
                User?.Identity?.Name ?? UserName(),
                "(Allocate Hotels To User)," + targetId + "," + written.ToString(CultureInfo.InvariantCulture),
                CancellationToken.None).ConfigureAwait(false);

            return string.Empty;
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "CreateUser: the user's hotels could not be saved.");
            return notSaved;
        }
    }

    /// <summary>
    /// The Details tab: the hotels of one user, replaced by the ticked list. An empty list
    /// takes every hotel away. Same gate, same service and same log line as the hotel field
    /// the Add User form used to carry.
    /// </summary>
    [HttpPost("hotels")]
    [ValidateAntiForgeryToken]
    public Task<IActionResult> Hotels([FromBody] CreateUserHotelsRequest? request, CancellationToken ct)
    {
        return RunAsync(async audit =>
        {
            var hid = (request?.Hid ?? string.Empty).Trim();
            if (request == null || !CreateUserService.IsValidId(hid)) { return Bad("That user no longer exists.", string.Empty); }

            var hotelIds = (request.Hotels ?? new List<string>())
                .Where(h => !string.IsNullOrWhiteSpace(h))
                .Select(h => h.Trim())
                .Where(h => h.Length <= HotelsToUserRules.MaxIdLength)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (hotelIds.Count > HotelsToUserRules.MaxHotelsPerAllocate)
            {
                return Bad("That is more hotels than one save can carry.", "Hotels");
            }

            // the same switch and the same roles Hotels to User checks
            var enforceRole = HotelsToUserRules.EnforceAllocateRole;
            if (enforceRole)
            {
                var role = await _hotels.GetRoleAsync(UserId(), ct).ConfigureAwait(false);
                var mayAllocate = role != null && HotelsToUserRules.AllocateRoles.Any(
                    r => string.Equals(r.Trim(), role.Trim(), StringComparison.OrdinalIgnoreCase));
                if (!mayAllocate) { return Bad("Your account is not allowed to change hotels.", string.Empty); }
            }

            // the user_id the hotels hang on - read back, never taken from the page
            var rows = await _service.GetUsersAsync(ct).ConfigureAwait(false);
            var targetId = rows.FirstOrDefault(r => string.Equals(r.Hid, hid, StringComparison.Ordinal))?.UserId ?? string.Empty;
            if (targetId.Length == 0 || !await _hotels.IsAllocatableUserAsync(targetId, ct).ConfigureAwait(false))
            {
                return Bad("That user no longer exists.", string.Empty);
            }

            int written;
            if (hotelIds.Count == 0)
            {
                await _hotels.ClearAsync(targetId, ct).ConfigureAwait(false);
                written = 0;
            }
            else
            {
                written = await _hotels.AllocateAsync(targetId, hotelIds, ct).ConfigureAwait(false);
                if (written == 0) { return Bad("None of those hotels exist any more. Reload the page.", "Hotels"); }
            }

            await _hotels.WriteLogAsync(
                HotelId(),
                UserName(),
                User?.Identity?.Name ?? UserName(),
                "(Allocate Hotels To User)," + targetId + "," + written.ToString(CultureInfo.InvariantCulture),
                CancellationToken.None).ConfigureAwait(false);

            return new CreateUserResult
            {
                Ok = true,
                Message = written == 0 ? "No hotel is assigned now."
                        : written == 1 ? "1 hotel is assigned now."
                        : written.ToString(CultureInfo.InvariantCulture) + " hotels are assigned now."
            };
        }, false, ct);
    }

    /// <summary>
    /// What a new user is given without being asked: the Change Property page (YourHotels)
    /// and the action that opens a hotel from it (OpenHotelDashboard).
    ///
    /// Nothing new is written here. The page goes through Pages to General User's own
    /// AllocateAsync and the action through Super Action Permissions' own SaveAsync, with
    /// the keys the User Access tab sends ("Main Users" and userId|userId|-1). That one row
    /// is what YourHotelsService reads for every hotel of the user, so it covers each hotel
    /// the user has now and any hotel given later; which hotels can be opened is still
    /// decided by the user's hotel list.
    ///
    /// A failure never undoes the user: it comes back as a message for the page.
    /// </summary>
    private async Task<(bool Ok, string Message)> GiveChangePropertyAsync(
        string userName, CreateUserAudit audit, CancellationToken ct)
    {
        const string byHand = " Allocate it in User Access.";
        const string halfDone = "Change Property was allocated, but its permission to open a hotel was not.";
        var pageDone = false;

        try
        {
            // the user_id the rows hang on - read back, never taken from the page
            var rows = await _service.GetUsersAsync(ct).ConfigureAwait(false);
            var targetId = rows
                .FirstOrDefault(r => string.Equals(r.UserName, userName, StringComparison.OrdinalIgnoreCase))
                ?.UserId ?? string.Empty;

            if (targetId.Length == 0)
            {
                return (false, "Change Property was not allocated: the new user could not be read back." + byHand);
            }

            var pageAudit = new PagesToGeneralUserAudit
            {
                UserId = audit.UserId,
                UserName = audit.UserName,
                HotelId = audit.HotelId,
                SystemName = audit.SystemName,
                Ip = audit.Ip
            };

            var page = await _pages.AllocateAsync(
                new[] { CreateUserAutoAccess.PageName }, new[] { targetId }, false, pageAudit, ct).ConfigureAwait(false);

            if (!page.Ok)
            {
                _logger.LogWarning("CreateUser: Change Property was not allocated to {UserId}: {Reason}", targetId, page.Message);
                return (false, "Change Property was not allocated automatically." + byHand);
            }

            pageDone = true;

            // the same log line Pages to General User writes for an allocation
            await _pages.WriteLogAsync(
                "(Pages Allocated To General Users) Users: 1, Pages: 1, Target: NEW USER (automatic)",
                pageAudit, CancellationToken.None).ConfigureAwait(false);

            // the action, by the ids PageActionsTB holds for it
            var actions = await _actions.GetPageActionsAsync(ct).ConfigureAwait(false);
            var open = actions.FirstOrDefault(a =>
                string.Equals(a.PageName.Trim(), CreateUserAutoAccess.PageName, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(a.ActionName.Trim(), CreateUserAutoAccess.ActionName, StringComparison.OrdinalIgnoreCase));

            if (open == null || open.MenuId <= 0 || open.ActionId <= 0)
            {
                // not registered as an action: Change Property then asks for nothing more
                return (true, "Change Property was allocated automatically.");
            }

            var permissions = _permissions ?? new SuperActionPermissionsService(_configuration);
            var saved = await permissions.SaveAsync(
                new SuperActionPermissionsSaveRequest
                {
                    Hotels = new List<string> { SuperActionPermissionsHotelOption.MainUsersId + "|" + SuperActionPermissionsHotelOption.MainUsersId },
                    Users = new List<string> { targetId + "|" + targetId + "|" + SuperActionPermissionsHotelOption.MainUsersId },
                    Permissions = new List<SuperActionPermissionsSaveItem>
                    {
                        new SuperActionPermissionsSaveItem { MenuId = open.MenuId, ActionId = open.ActionId, Allowed = true }
                    }
                },
                new SuperActionPermissionsScope
                {
                    SessionHotelId = First(Session("hotel"), audit.HotelId),
                    UserId = audit.UserId,
                    UserName = audit.UserName,
                    Role = Session("Role"),
                    AdminRoles = _permissionAdminRoles,
                    IpAddress = audit.Ip,
                    MachineName = audit.SystemName
                },
                ct).ConfigureAwait(false);

            if (!saved.Ok)
            {
                _logger.LogWarning("CreateUser: the open-hotel permission was not saved for {UserId}: {Reason}", targetId, saved.Message);
                return (false, halfDone + byHand);
            }

            return (true, "Change Property and its permission to open a hotel were allocated automatically.");
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "CreateUser: Change Property could not be allocated to the new user.");
            return (false, (pageDone ? halfDone : "Change Property was not allocated automatically.") + byHand);
        }
    }

    [HttpPost("delete")]
    [ValidateAntiForgeryToken]
    public Task<IActionResult> Delete([FromBody] CreateUserRowRequest? request, CancellationToken ct)
    {
        return RunAsync(async audit =>
        {
            var hid = (request?.Hid ?? string.Empty).Trim();
            if (!CreateUserService.IsValidId(hid)) { return Bad("No user was selected.", string.Empty); }

            // a caller must not delete their own login and lock themselves out. This fails
            // CLOSED: if the caller cannot be identified at all, the delete is refused.
            if (_selfHid.Length == 0)
            {
                return Bad("Your own account could not be identified, so nothing was deleted.", string.Empty);
            }
            if (string.Equals(hid, _selfHid, StringComparison.Ordinal))
            {
                return Bad("You cannot delete the account you are signed in with.", string.Empty);
            }

            return await _service.DeleteAsync(hid, audit, ct).ConfigureAwait(false);
        }, false, ct);
    }

    [HttpPost("toggle")]
    [ValidateAntiForgeryToken]
    public Task<IActionResult> Toggle([FromBody] CreateUserRowRequest? request, CancellationToken ct)
    {
        return RunAsync(async audit =>
        {
            var hid = (request?.Hid ?? string.Empty).Trim();
            if (!CreateUserService.IsValidId(hid)) { return Bad("No user was selected.", string.Empty); }
            return await _service.ToggleAllowAsync(hid, audit, ct).ConfigureAwait(false);
        }, false, ct);
    }

    [HttpPost("addrole")]
    [ValidateAntiForgeryToken]
    public Task<IActionResult> AddRole([FromBody] CreateUserRoleRequest? request, CancellationToken ct)
    {
        return RunAsync(async audit =>
        {
            var role = (request?.Role ?? string.Empty).Trim();
            var page = (request?.HomePage ?? string.Empty).Trim();

            if (role.Length == 0) { return Bad("Enter a role name.", "Role"); }
            if (role.Length > CreateUserOptions.MaxRoleLength) { return Bad("That role name is too long.", "Role"); }
            if (string.Equals(role, CreateUserOptions.HiddenRole, StringComparison.OrdinalIgnoreCase))
            {
                return Bad("That role name is reserved.", "Role");
            }
            if (page.Length == 0) { return Bad("Choose a home page.", "HomePage"); }

            return await _service.AddRoleAsync(role, page, audit, ct).ConfigureAwait(false);
        }, true, ct);
    }

    [HttpPost("editrole")]
    [ValidateAntiForgeryToken]
    public Task<IActionResult> EditRole([FromBody] CreateUserRoleRequest? request, CancellationToken ct)
    {
        return RunAsync(async audit =>
        {
            var role = (request?.Role ?? string.Empty).Trim();
            var page = (request?.HomePage ?? string.Empty).Trim();

            if (role.Length == 0) { return Bad("Choose a role.", "Role"); }
            if (page.Length == 0) { return Bad("Choose a home page.", "HomePage"); }

            return await _service.EditRoleAsync(role, page, audit, ct).ConfigureAwait(false);
        }, true, ct);
    }

    // ------------------------------------------------------------------ small helpers

    private static CreateUserResult Bad(string message, string field)
    {
        return new CreateUserResult { Ok = false, Message = message, Field = field };
    }

}
