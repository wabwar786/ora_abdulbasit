using System.Globalization;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Orapmshms.Models;
using Orapmshms.Services;

namespace Orapmshms.Controllers;

/// <summary>
/// Email Templates (menu page name "EmailTemplates"): each hotel writes its own wording, header and policies
/// for the emails ORA PMS sends by itself, on one screen with a live preview.
///
/// Session, account and subscription are checked by the global PmsMasterActionFilter. The hotel and the acting
/// user always come from the signed-in session (IPmsMasterService), never from the URL or the request body.
/// Every change is a POST with the anti-forgery token (RequestVerificationToken header) and answers JSON.
/// The preview is built on the server by the same code that builds the real emails.
/// Like the other pages of ORA PMS, who sees this page is decided by the menu (Add Menu + page allocation);
/// the controller itself does not look the page up in PagesToUserTB.
/// </summary>
[Authorize]
public sealed class EmailTemplatesController : Controller
{
    /// <summary>Largest logo or banner accepted. The page makes pictures smaller before it sends them.</summary>
    private const long MaxUploadBytes = 2 * 1024 * 1024;

    private const string UploadRoot = "uploads/email-templates";

    /// <summary>
    /// How this module writes JSON (camelCase, no reference tracking), whatever the host's own JSON settings are:
    /// the page script and the answers always agree. The default encoder is kept: it escapes &lt;, &gt; and &amp;.
    /// </summary>
    public static readonly System.Text.Json.JsonSerializerOptions JsonSettings = new(System.Text.Json.JsonSerializerDefaults.Web);

    /// <summary>Folders a stored property logo is looked for in, under wwwroot (the same list Property Settings uses).</summary>
    private static readonly string[] LogoFolders = { "", "LogoImages", "img", "Images", "images", "HotelImages", "uploads", "Upload", "assets" };

    private readonly IPmsMasterService _masterService;
    private readonly IConfiguration _configuration;
    private readonly IEmailTemplateService _service;
    private readonly IWebHostEnvironment _environment;
    private readonly ILogger<EmailTemplatesController> _logger;

    public EmailTemplatesController(
        IPmsMasterService masterService,
        IConfiguration configuration,
        ILoggerFactory loggerFactory,
        IServiceProvider services,
        IWebHostEnvironment environment)
    {
        _masterService = masterService;
        _configuration = configuration;
        _environment = environment;
        _logger = loggerFactory.CreateLogger<EmailTemplatesController>();

        // Uses the DI registration when one exists; otherwise the default, so Program.cs does not have to change.
        _service = services.GetService<IEmailTemplateService>()
            ?? new EmailTemplateService(configuration, loggerFactory.CreateLogger<EmailTemplateService>());
    }

    /// <summary>The menu builds its links as PageName.aspx?...: they land here. The query values are ignored.</summary>
    [HttpGet("/EmailTemplates.aspx")]
    public IActionResult LegacyIndex() => RedirectToAction(nameof(Index));

    [HttpGet("/EmailTemplates")]
    public async Task<IActionResult> Index(CancellationToken cancellationToken = default)
    {
        var master = await _masterService.GetOrBuildAsync(HttpContext, cancellationToken);
        if (!master.IsValidSession) return RedirectToLogin();

        var model = new EmailTemplatePageViewModel { HotelName = master.HotelName, CanEdit = HasHotel(master) };
        if (!model.CanEdit)
        {
            model.LoadFailed = true;
        }
        else
        {
            try
            {
                model.Data = await LoadAsync(master, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Email Templates page failed to load for hotel {HotelId}.", master.HotelId);
                model.LoadFailed = true;
            }
        }

        Response.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate";
        ViewData["Title"] = "Email Templates";
        return View(model);
    }

    /// <summary>
    /// The email built from what is in the editor right now. Nothing is saved. Not rate limited on purpose:
    /// it is called while the hotel types (the page waits between calls and never has two running).
    /// </summary>
    [HttpPost("/EmailTemplates/Preview")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Preview([FromBody] EmailTemplatePreviewRequest? request, CancellationToken cancellationToken = default)
    {
        var master = await _masterService.GetOrBuildAsync(HttpContext, cancellationToken);
        if (!HasHotel(master)) return Unauthorized();
        try
        {
            Response.Headers["Cache-Control"] = "no-store";
            return Json(await _service.PreviewAsync(BuildContext(master), request ?? new EmailTemplatePreviewRequest(), cancellationToken), JsonSettings);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Email Templates preview failed for hotel {HotelId}.", master.HotelId);
            return Json(new EmailTemplatePreviewResult { Ok = false, Message = "The preview could not be built. Try again." }, JsonSettings);
        }
    }

    [HttpPost("/EmailTemplates/Save")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("api")]
    public Task<IActionResult> Save([FromBody] EmailTemplateSaveRequest? request, CancellationToken cancellationToken = default) =>
        RunAsync("save", (context, ct) => _service.SaveTemplateAsync(context, request ?? new EmailTemplateSaveRequest(), ct), cancellationToken);

    /// <summary>The hotel starts using Email Templates as they stand, without changing a word.</summary>
    [HttpPost("/EmailTemplates/Activate")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("api")]
    public Task<IActionResult> Activate(CancellationToken cancellationToken = default) =>
        RunAsync("activate", (context, ct) => _service.ActivateAsync(context, ct), cancellationToken);

    [HttpPost("/EmailTemplates/Restore")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("api")]
    public Task<IActionResult> Restore([FromBody] EmailTemplateKeyRequest? request, CancellationToken cancellationToken = default) =>
        RunAsync("restore", (context, ct) => _service.RestoreTemplateAsync(context, request?.Key, ct), cancellationToken);

    [HttpPost("/EmailTemplates/SavePolicies")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("api")]
    public Task<IActionResult> SavePolicies([FromBody] EmailTemplatePoliciesRequest? request, CancellationToken cancellationToken = default) =>
        RunAsync("policies", (context, ct) => _service.SavePoliciesAsync(context, request?.Html, ct), cancellationToken);

    [HttpPost("/EmailTemplates/SendTest")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("api")]
    public Task<IActionResult> SendTest([FromBody] EmailTemplateTestRequest? request, CancellationToken cancellationToken = default) =>
        RunAsync("test", (context, ct) => _service.SendTestAsync(context, request ?? new EmailTemplateTestRequest(), ct), cancellationToken);

    /// <summary>
    /// Header and colours. A form post, because a logo or a banner picture may come with it. A picture is
    /// checked here (PNG or JPG by its first bytes, size, shape) and stored under wwwroot/uploads/email-templates/
    /// in the hotel's own folder under a name made here. If the save then fails, the new files are removed again.
    /// </summary>
    [HttpPost("/EmailTemplates/SaveHeader")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("api")]
    [RequestSizeLimit(6 * 1024 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = 6 * 1024 * 1024)]
    public async Task<IActionResult> SaveHeader(
        [FromForm] string? style, [FromForm] string? name, [FromForm] string? second, [FromForm] string? logo,
        [FromForm] string? color, [FromForm] string? accent, IFormFile? logoFile, IFormFile? bannerFile,
        CancellationToken cancellationToken = default)
    {
        var master = await _masterService.GetOrBuildAsync(HttpContext, cancellationToken);
        if (!HasHotel(master)) return Unauthorized();

        var request = new EmailTemplateBrandRequest
        {
            Brand = new EmailTemplateBrand { Style = style ?? string.Empty, Name = name ?? string.Empty, Second = second ?? string.Empty, Logo = logo ?? string.Empty, Color = color ?? string.Empty, Accent = accent ?? string.Empty }
        };
        var stored = new List<string>();
        try
        {
            if (logoFile is { Length: > 0 })
            {
                var saved = await StoreUploadAsync(logoFile, "logo", master.HotelId, cancellationToken);
                if (saved.Error.Length > 0) return Json(EmailTemplateResult.Invalid(new Dictionary<string, string> { ["head"] = saved.Error }), JsonSettings);
                stored.Add(saved.Path);
                request.NewLogoPath = saved.Path; request.NewLogoWidth = saved.Width; request.NewLogoHeight = saved.Height;
            }
            if (bannerFile is { Length: > 0 })
            {
                var saved = await StoreUploadAsync(bannerFile, "banner", master.HotelId, cancellationToken);
                if (saved.Error.Length > 0)
                {
                    DeleteUploads(stored, master.HotelId);
                    return Json(EmailTemplateResult.Invalid(new Dictionary<string, string> { ["head"] = saved.Error }), JsonSettings);
                }
                stored.Add(saved.Path);
                request.NewBannerPath = saved.Path;
            }

            var result = await _service.SaveBrandAsync(BuildContext(master), request, cancellationToken);
            if (!result.Ok) DeleteUploads(stored, master.HotelId);
            else
            {
                // a new picture that the save did not take (e.g. a logo sent while "Hotel name" is chosen) is not kept either
                var kept = new[] { result.Brand?.LogoPath, result.Brand?.BannerPath };
                DeleteUploads(stored.Where(p => !kept.Contains(p)).Concat(result.ReplacedPaths).ToList(), master.HotelId);
            }
            Response.Headers["Cache-Control"] = "no-store";
            return Json(result, JsonSettings);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DeleteUploads(stored, master.HotelId);
            _logger.LogError(ex, "Email Templates header save failed for hotel {HotelId}.", master.HotelId);
            return Json(EmailTemplateResult.Fail("The header could not be saved. Try again."), JsonSettings);
        }
    }

    // ------------------------------------------------------------------ helpers

    private static bool HasHotel(PmsMasterViewModel master)
    {
        var hotel = (master.HotelId ?? string.Empty).Trim();
        return master.IsValidSession && hotel.Length > 0 && hotel != "-1";
    }

    private IActionResult RedirectToLogin()
    {
        var returnUrl = Uri.EscapeDataString(Request.Path + Request.QueryString);
        return Redirect("/LoginHMS?returnUrl=" + returnUrl);
    }

    private async Task<IActionResult> RunAsync(string what, Func<EmailTemplateContext, CancellationToken, Task<EmailTemplateResult>> work, CancellationToken cancellationToken)
    {
        var master = await _masterService.GetOrBuildAsync(HttpContext, cancellationToken);
        if (!HasHotel(master)) return Unauthorized();
        try
        {
            Response.Headers["Cache-Control"] = "no-store";
            return Json(await work(BuildContext(master), cancellationToken), JsonSettings);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Email Templates {Action} failed for hotel {HotelId}.", what, master.HotelId);
            return Json(EmailTemplateResult.Fail("That could not be done. Try again."), JsonSettings);
        }
    }

    private Task<EmailTemplatePageData> LoadAsync(PmsMasterViewModel master, CancellationToken cancellationToken) =>
        _service.GetPageAsync(BuildContext(master), cancellationToken);

    private EmailTemplateContext BuildContext(PmsMasterViewModel master) => new()
    {
        HotelId = (master.HotelId ?? string.Empty).Trim(),
        User = string.IsNullOrWhiteSpace(master.UserName) ? (master.UserId ?? string.Empty) : master.UserName,
        SiteUrl = SiteAddress(),
        PathBase = Request.PathBase.Value ?? string.Empty,
        FindPropertyLogo = FindPropertyLogo
    };

    /// <summary>
    /// The address of this site as the outside world reaches it: emails load their pictures from it.
    /// "PayNow:PublicBaseUrl" is used when the project has it (the same setting the payment links use);
    /// otherwise it is the address this request came in on, as everywhere else in the project.
    /// The service ignores an address that is localhost or private.
    /// </summary>
    private string SiteAddress()
    {
        var configured = (_configuration["PayNow:PublicBaseUrl"] ?? string.Empty).Trim().TrimEnd('/');
        if (Uri.TryCreate(configured, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
            return configured;
        return Request.Host.HasValue ? Request.Scheme + "://" + Request.Host.Value + Request.PathBase.Value : string.Empty;
    }

    /// <summary>What was found for a stored logo value, kept for half a minute: the preview asks on every change.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime At, EmailTemplateLogoFile File)> LogoCache = new(StringComparer.Ordinal);

    private EmailTemplateLogoFile FindPropertyLogo(string? stored)
    {
        var key = (_environment.WebRootPath ?? string.Empty) + "|" + (stored ?? string.Empty);
        if (LogoCache.TryGetValue(key, out var hit) && DateTime.UtcNow - hit.At < TimeSpan.FromSeconds(30)) return hit.File;
        var found = LookForPropertyLogo(stored);
        if (LogoCache.Count > 500) LogoCache.Clear();
        LogoCache[key] = (DateTime.UtcNow, found);
        return found;
    }

    /// <summary>
    /// Where the hotel's property logo is under wwwroot. The stored value can be a full address, a path, or a
    /// bare file name that sits in one of several folders. Nothing outside wwwroot is ever used.
    /// </summary>
    private EmailTemplateLogoFile LookForPropertyLogo(string? stored)
    {
        var none = new EmailTemplateLogoFile();
        var value = (stored ?? string.Empty).Trim().Replace('\\', '/');
        if (value.Length == 0) return none;
        if (value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || value.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            return Uri.TryCreate(value, UriKind.Absolute, out _) ? new EmailTemplateLogoFile { Path = value, Message = Warning(value) } : none;

        while (value.StartsWith("~/", StringComparison.Ordinal) || value.StartsWith("./", StringComparison.Ordinal) ||
               value.StartsWith("../", StringComparison.Ordinal) || value.StartsWith('/'))
            value = value[(value.IndexOf('/') + 1)..];
        if (value.Length == 0 || value.Contains("..", StringComparison.Ordinal) || value.Contains(':')) return none;

        var webRoot = _environment.WebRootPath ?? string.Empty;
        if (webRoot.Length == 0) return none;

        var fileName = value.Contains('/') ? value[(value.LastIndexOf('/') + 1)..] : value;
        var candidates = new List<string> { value };
        candidates.AddRange(LogoFolders.Select(folder => folder.Length == 0 ? fileName : folder + "/" + fileName));
        foreach (var candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var full = FullPathUnder(webRoot, candidate);
            if (full is null || !System.IO.File.Exists(full)) continue;
            var (width, height) = ReadSize(full);
            return new EmailTemplateLogoFile { Path = candidate, Width = width, Height = height, Message = Warning(candidate) };
        }
        return none;

        static string Warning(string path)
        {
            var extension = Path.GetExtension(path.Split('?')[0]).ToLowerInvariant();
            return extension is ".webp" or ".svg" or ".gif" or ".bmp"
                ? "The property logo is a " + extension.TrimStart('.').ToUpperInvariant() + " file, which some mail programs (such as Outlook) cannot show. Upload a PNG or JPG for emails."
                : string.Empty;
        }
    }

    /// <summary>The full path of an app-relative path, or null when it would leave the folder.</summary>
    private static string? FullPathUnder(string root, string relative)
    {
        try
        {
            var rootFull = Path.GetFullPath(root);
            var full = Path.GetFullPath(Path.Combine(rootFull, relative.Replace('/', Path.DirectorySeparatorChar)));
            var prefix = rootFull.EndsWith(Path.DirectorySeparatorChar) ? rootFull : rootFull + Path.DirectorySeparatorChar;
            return full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? full : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static (int Width, int Height) ReadSize(string fullPath)
    {
        try
        {
            using var stream = System.IO.File.OpenRead(fullPath);
            var buffer = new byte[(int)Math.Min(stream.Length, 256 * 1024)];
            var read = stream.Read(buffer, 0, buffer.Length);
            var kind = PictureKind(buffer.AsSpan(0, read), out var width, out var height);
            return kind.Length == 0 ? (0, 0) : (width, height);
        }
        catch (IOException) { return (0, 0); }
        catch (UnauthorizedAccessException) { return (0, 0); }
    }

    /// <summary>"png", "jpg" or "" from the first bytes of a file, with its size in pixels.</summary>
    private static string PictureKind(ReadOnlySpan<byte> bytes, out int width, out int height)
    {
        width = 0; height = 0;
        ReadOnlySpan<byte> png = stackalloc byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        if (bytes.Length >= 24 && bytes[..8].SequenceEqual(png) && bytes[12] == (byte)'I' && bytes[13] == (byte)'H' && bytes[14] == (byte)'D' && bytes[15] == (byte)'R')
        {
            width = (bytes[16] << 24) | (bytes[17] << 16) | (bytes[18] << 8) | bytes[19];
            height = (bytes[20] << 24) | (bytes[21] << 16) | (bytes[22] << 8) | bytes[23];
            return width > 0 && height > 0 ? "png" : string.Empty;
        }
        if (bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
        {
            var i = 2;
            while (i + 9 < bytes.Length)
            {
                if (bytes[i] != 0xFF) { i++; continue; }
                var marker = bytes[i + 1];
                if (marker == 0xFF) { i++; continue; }
                if (marker is 0xD8 or 0x01 || (marker >= 0xD0 && marker <= 0xD7)) { i += 2; continue; }
                var length = (bytes[i + 2] << 8) | bytes[i + 3];
                if (length < 2) break;
                if (marker >= 0xC0 && marker <= 0xCF && marker != 0xC4 && marker != 0xC8 && marker != 0xCC)
                {
                    height = (bytes[i + 5] << 8) | bytes[i + 6];
                    width = (bytes[i + 7] << 8) | bytes[i + 8];
                    return width > 0 && height > 0 ? "jpg" : string.Empty;
                }
                i += 2 + length;
            }
        }
        return string.Empty;
    }

    private async Task<(string Path, int Width, int Height, string Error)> StoreUploadAsync(IFormFile file, string kind, string hotelId, CancellationToken cancellationToken)
    {
        if (file.Length > MaxUploadBytes) return (string.Empty, 0, 0, "That picture is too large. Choose one of up to 2 MB.");
        var webRoot = _environment.WebRootPath ?? string.Empty;
        if (webRoot.Length == 0) return (string.Empty, 0, 0, "Pictures cannot be stored on this server.");

        byte[] bytes;
        await using (var input = file.OpenReadStream())
        using (var memory = new MemoryStream((int)file.Length))
        {
            await input.CopyToAsync(memory, cancellationToken);
            bytes = memory.ToArray();
        }

        // The kind of file comes from its first bytes, never from its name or the type the browser reports.
        var type = PictureKind(bytes, out var width, out var height);
        if (type.Length == 0) return (string.Empty, 0, 0, "Choose a PNG or JPG picture.");
        if (width > 4000 || height > 4000) return (string.Empty, 0, 0, "That picture is too large. Choose one of up to 4000 pixels on each side.");
        if (kind == "banner" && width < height * 1.6) return (string.Empty, 0, 0, "Choose a wide picture: at least 1.6 times as wide as it is tall.");

        var relative = UploadRoot + "/" + EmailTemplateService.SafeFolder(hotelId) + "/" + kind + "-" +
            DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + "-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant() + "." + type;
        var full = FullPathUnder(webRoot, relative);
        if (full is null) return (string.Empty, 0, 0, "Pictures cannot be stored on this server.");

        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        await System.IO.File.WriteAllBytesAsync(full, bytes, cancellationToken);
        return (relative, width, height, string.Empty);
    }

    /// <summary>Removes pictures this module stored for this hotel. Any other path is left alone.</summary>
    private void DeleteUploads(IReadOnlyCollection<string> paths, string hotelId)
    {
        var webRoot = _environment.WebRootPath ?? string.Empty;
        var own = UploadRoot + "/" + EmailTemplateService.SafeFolder(hotelId) + "/";
        foreach (var path in paths)
        {
            if (webRoot.Length == 0 || string.IsNullOrEmpty(path) || !path.StartsWith(own, StringComparison.Ordinal) || path.Contains("..", StringComparison.Ordinal)) continue;
            var full = FullPathUnder(webRoot, path);
            if (full is null) continue;
            try { if (System.IO.File.Exists(full)) System.IO.File.Delete(full); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Email Templates: an old picture could not be removed ({Path}).", path);
            }
        }
    }
}
