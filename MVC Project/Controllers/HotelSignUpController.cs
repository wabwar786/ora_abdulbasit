#nullable enable

using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Orapmshms.Models;
using Orapmshms.Services;

namespace Orapmshms.Controllers;

/// <summary>
/// Create a property account.
///
/// This page is deliberately open to anyone - it is how a new customer signs
/// up - which is exactly why everything below is here. The Web Forms page had
/// no antiforgery token, no server-side validation, no upload checks and no
/// rate limit, and it showed raw exception text to the visitor.
/// </summary>
[AllowAnonymous]
[Route("HotelSignUp")]
public sealed class HotelSignUpController : Controller
{
    private readonly IHotelSignUpService _service;
    private readonly IWebHostEnvironment _environment;
    private readonly bool _showDetail;
    private readonly int _maxAttempts;

    /// <summary>
    /// SELF-CONTAINED ON PURPOSE.
    ///
    /// IServiceProvider, IConfiguration and IWebHostEnvironment are registered
    /// by the host itself in every ASP.NET Core app, so this controller can
    /// always be activated and the page can never fail with "Unable to resolve
    /// service for type IHotelSignUpService". The service is taken from DI when
    /// Program.cs registers it and built here when it does not, so the module
    /// needs NO line in Program.cs and nothing shared can conflict on merge.
    /// </summary>
    public HotelSignUpController(
        IServiceProvider services,
        IConfiguration configuration,
        IWebHostEnvironment environment)
    {
        _service = services.GetService<IHotelSignUpService>()
                   ?? new HotelSignUpService(
                          configuration,
                          services.GetService<ILogger<HotelSignUpService>>()
                          ?? NullLogger<HotelSignUpService>.Instance);

        _environment = environment;
        _showDetail = environment != null && environment.IsDevelopment();

        // Optional. "HotelSignUp": { "MaxAttemptsPerWindow": 6 } in
        // appsettings.json changes how many sign-ups one connection may try in
        // ten minutes. Absent means 6. Read as a plain string so the module
        // needs nothing beyond IConfiguration.
        _maxAttempts = DefaultMaxAttempts;
        if (int.TryParse(configuration["HotelSignUp:MaxAttemptsPerWindow"], out var configured)
            && configured > 0 && configured <= 10000)
        {
            _maxAttempts = configured;
        }
    }

    // ================================================================= page

    [HttpGet("")]
    [HttpGet("Index")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        NoStore();

        var model = new HotelSignUpViewModel();

        try
        {
            var (countries, currencies) = await _service.GetListsAsync(ct).ConfigureAwait(false);
            model.Countries = countries;
            model.Currencies = currencies;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception error)
        {
            await _service.LogErrorAsync(error, string.Empty, string.Empty, ct).ConfigureAwait(false);
            model.ErrorMessage = _showDetail
                ? "The sign-up page could not be loaded: " + error.Message
                : "The sign-up page could not be loaded. Please try again in a moment.";
        }

        // Carried through from the super-user link, exactly as the legacy page
        // did. These are opaque to us - only the service decodes them.
        var q = Request.Query;
        model.Form.Rl = Q(q["rl"]);
        model.Form.Un = Q(q["UN"]);
        model.Form.Ud = Q(q["UD"]);
        model.Form.Hd = Q(q["hd"]);
        model.Form.Hr = Q(q["hr"]);
        model.Form.Hn = Q(q["hn"]);
        model.Form.Ne = Q(q["ne"]);

        return View(model);
    }

    // ============================================================ the cities

    /// <summary>
    /// Replaces the AutoPostBack the country dropdown used to do. The old one
    /// reloaded the whole page and emptied every field the visitor had typed.
    /// </summary>
    [HttpPost("Cities")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Cities([FromForm] string? country, CancellationToken ct)
    {
        NoStore();

        try
        {
            var cities = await _service
                .GetCitiesAsync(Trim(country, 100), ct)
                .ConfigureAwait(false);

            return Json(new { ok = true, cities });
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception error)
        {
            await _service.LogErrorAsync(error, string.Empty, string.Empty, ct).ConfigureAwait(false);
            return Json(new { ok = false, message = "Cities could not be loaded." });
        }
    }

    // =========================================================== the sign-up

    [HttpPost("Create")]
    [ValidateAntiForgeryToken]
    [RequestSizeLimit(4 * 1024 * 1024)]
    public async Task<IActionResult> Create([FromForm] HotelSignUpForm form, CancellationToken ct)
    {
        NoStore();

        if (form is null) return Json(HotelSignUpResult.Failed("Nothing was received. Please try again."));

        // A real visitor never fills this field - it is invisible and has no
        // label. Anything in it means a bot filled every input on the page.
        if (form.Website.Length > 0)
            return Json(HotelSignUpResult.Failed("Sign-up could not be completed."));

        if (!Allowed(out var wait))
            return Json(HotelSignUpResult.Failed(
                "Too many attempts from this connection. Please wait " + wait + " seconds and try again."));

        var errors = form.Validate();
        if (errors.Count > 0) return Json(HotelSignUpResult.Invalid(errors));

        await KeepCarriedValuesForSuperUsersOnlyAsync(form, ct).ConfigureAwait(false);

        var logoPath = string.Empty;
        var imagePath = string.Empty;

        try
        {
            // the early check, so a duplicate costs nothing; the service
            // checks again inside the transaction, which is what actually
            // decides it
            if (!await _service.IsAvailableAsync(form.Email, form.UserName, ct).ConfigureAwait(false))
                return Json(HotelSignUpResult.Failed(
                    "There is already an account with this email or username. Please try another one."));

            logoPath = await SaveAsync(form.LogoFile, "LogoImages", ct).ConfigureAwait(false);
            imagePath = await SaveAsync(form.CoverFile, "HotelImages", ct).ConfigureAwait(false);

            var result = await _service.CreateAsync(
                form, logoPath, imagePath,
                Environment.MachineName, ClientIp(), ct).ConfigureAwait(false);

            // a failed attempt must not leave its images behind
            if (!result.Success)
            {
                Discard(logoPath);
                Discard(imagePath);
            }

            return Json(result);
        }
        catch (OperationCanceledException)
        {
            Discard(logoPath);
            Discard(imagePath);
            throw;
        }
        catch (Exception error)
        {
            Discard(logoPath);
            Discard(imagePath);

            await _service.LogErrorAsync(error, string.Empty, form.UserName, ct).ConfigureAwait(false);

            return Json(HotelSignUpResult.Failed(_showDetail
                ? "Something went wrong: " + error.Message
                : "Something went wrong. Please try again later."));
        }
    }

    // ============================================================== uploads

    /// <summary>
    /// Writes an uploaded image and returns the relative path stored in the
    /// database, in the same "folder/name" shape the legacy page stored.
    ///
    /// The name is generated, never taken from the browser, and the folder is
    /// resolved against the web root so a crafted name cannot climb out of it.
    /// </summary>
    private async Task<string> SaveAsync(IFormFile? file, string folder, CancellationToken ct)
    {
        if (file is null || file.Length == 0) return string.Empty;
        if (file.Length > HotelSignUpForm.MaxUploadBytes) return string.Empty;
        if (!HotelSignUpUpload.LooksLikeAnImage(file)) return string.Empty;

        var root = _environment?.WebRootPath;
        if (string.IsNullOrEmpty(root)) return string.Empty;

        var directory = Path.Combine(root, folder);
        Directory.CreateDirectory(directory);

        var name = HotelSignUpUpload.SafeFileName(file);
        var full = Path.GetFullPath(Path.Combine(directory, name));

        // belt and braces: the resolved path must still be inside the folder
        if (!full.StartsWith(Path.GetFullPath(directory) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            return string.Empty;

        await using (var stream = new FileStream(full, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            await file.CopyToAsync(stream, ct).ConfigureAwait(false);
        }

        return folder + "/" + name;
    }

    private void Discard(string relative)
    {
        if (relative.Length == 0) return;

        try
        {
            var root = _environment?.WebRootPath;
            if (string.IsNullOrEmpty(root)) return;

            var full = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
            if (!full.StartsWith(Path.GetFullPath(root) + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return;

            if (System.IO.File.Exists(full)) System.IO.File.Delete(full);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // =========================================================== rate limit

    /// <summary>
    /// Six attempts per IP per ten minutes. The page is open to the internet
    /// and every attempt writes several rows, so without this one script can
    /// fill HotelsSignUpTB overnight. In-process and module-local, so it needs
    /// no service registration and no change to Program.cs.
    /// </summary>
    private static readonly ConcurrentDictionary<string, (int Count, DateTime Since)> Attempts = new();
    private const int DefaultMaxAttempts = 6;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(10);
    private static DateTime _swept = DateTime.UtcNow;

    private bool Allowed(out int secondsToWait)
    {
        secondsToWait = 0;

        var now = DateTime.UtcNow;
        var ip = ClientIp();
        if (ip.Length == 0) ip = "unknown";

        // keep the dictionary from growing for ever
        if (now - _swept > Window)
        {
            _swept = now;
            foreach (var pair in Attempts)
            {
                if (now - pair.Value.Since > Window) Attempts.TryRemove(pair.Key, out _);
            }
        }

        var entry = Attempts.AddOrUpdate(
            ip,
            _ => (1, now),
            (_, old) => now - old.Since > Window ? (1, now) : (old.Count + 1, old.Since));

        if (entry.Count <= _maxAttempts) return true;

        secondsToWait = Math.Max(1, (int)(Window - (now - entry.Since)).TotalSeconds);
        return false;
    }

    private string ClientIp() =>
        HttpContext?.Connection?.RemoteIpAddress?.ToString() ?? string.Empty;

    // ============================================================== helpers

    /// <summary>
    /// Every response here is read once and must never be replayed - a back
    /// button after a sign-up must not re-show a filled form from the cache.
    /// </summary>
    private void NoStore()
    {
        Response.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate";
        Response.Headers["Pragma"] = "no-cache";
    }

    /// <summary>
    /// rl / UN / UD / hd / hr / hn / ne make a sign-up act FOR a super user: the
    /// service marks the trial request of "ne" as handled and answers with the
    /// super user's return address. This action is public, so before v1.1 anyone
    /// could post those values and make any trial request disappear from the
    /// Requests list.
    ///
    /// They now count only when the caller really is a signed-in super user -
    /// decided here, on the server, by the same IsSuperUserAsync that guards
    /// Accept in Property Control. From anyone else they are dropped and the
    /// sign-up carries on as an ordinary one. A sign-up that carries none of
    /// them (the public page) is not checked at all and costs nothing extra.
    /// Any doubt - no session, a lookup that fails - counts as "not a super user".
    /// </summary>
    private async Task KeepCarriedValuesForSuperUsersOnlyAsync(HotelSignUpForm form, CancellationToken ct)
    {
        if (form.Rl.Length == 0 && form.Un.Length == 0 && form.Ud.Length == 0 && form.Hd.Length == 0 &&
            form.Hr.Length == 0 && form.Hn.Length == 0 && form.Ne.Length == 0)
            return;

        var isSuperUser = false;
        try
        {
            var hotelId = (HttpContext.Session.GetString("hotel") ?? string.Empty).Trim();
            var userId = (HttpContext.Session.GetString("UserId") ?? string.Empty).Trim();

            // the sign-in the session was built from, for a session that has just been recycled
            if (hotelId.Length == 0) hotelId = (User?.FindFirst("hotel_id")?.Value ?? string.Empty).Trim();
            if (userId.Length == 0)
                userId = (User?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ?? string.Empty).Trim();

            if (hotelId.Length > 0 && userId.Length > 0)
            {
                var services = HttpContext.RequestServices;
                var control = services.GetService<IActivatePropertiesService>()
                              ?? new ActivatePropertiesService(
                                     services.GetRequiredService<IConfiguration>(),
                                     services.GetService<ILogger<ActivatePropertiesService>>());

                isSuperUser = await control.IsSuperUserAsync(hotelId, userId, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            isSuperUser = false;
        }

        if (isSuperUser) return;

        form.Rl = string.Empty;
        form.Un = string.Empty;
        form.Ud = string.Empty;
        form.Hd = string.Empty;
        form.Hr = string.Empty;
        form.Hn = string.Empty;
        form.Ne = string.Empty;
    }

    private static string Q(Microsoft.Extensions.Primitives.StringValues value) => Trim(value.ToString(), 400);

    private static string Trim(string? value, int max)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var text = value.Trim();
        return text.Length <= max ? text : text.Substring(0, max);
    }
}
