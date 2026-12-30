using System.Collections.Concurrent;
using System.Data;
using System.Globalization;
using System.Net;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Orapmshms.Models;

namespace Orapmshms.Services;

/// <summary>
/// Email Templates: each hotel's own wording, header and policies for the emails ORA PMS sends by itself.
///
/// Two tables (EmailTemplateTB, EmailBrandTB; see sql/EmailTemplates.sql). A hotel with no row in
/// EmailBrandTB has not started using Email Templates: ComposeAsync then answers null and the sending
/// services send their built-in email exactly as before. The first save on the page creates that row.
///
/// Every message is rebuilt from a short list of safe pieces (EmailTemplateHtml) both when it is saved and
/// when an email is built, and every value from a booking is HTML-encoded, so nothing typed on the page or
/// held in a booking can put markup of its own into an email.
///
/// The methods that touch the database are protected virtual, so the module can be run and tested end to end
/// without SQL Server. Nothing else overrides them.
/// </summary>
public class EmailTemplateService : IEmailTemplateService
{
    private const int CommandTimeoutSeconds = 30;
    private const int TestsPerMinute = 5;
    private const string UploadFolder = "uploads/email-templates/";

    /// <summary>When each hotel last sent test emails: a test goes to any address, so it is limited per hotel.</summary>
    private static readonly ConcurrentDictionary<string, Queue<DateTime>> TestLog = new(StringComparer.Ordinal);

    private readonly string _connectionString;
    private readonly ILogger _logger;

    public EmailTemplateService(IConfiguration configuration, ILogger<EmailTemplateService> logger)
    {
        _connectionString = configuration.GetConnectionString("con")
            ?? throw new InvalidOperationException("Connection string 'con' is missing.");
        _logger = logger;
    }

    /// <summary>For the sending services, which already hold the connection string (see EmailTemplateMail).</summary>
    internal EmailTemplateService(string connectionString, ILogger logger)
    {
        _connectionString = connectionString ?? string.Empty;
        _logger = logger;
    }

    // ================================================================== the page

    public async Task<EmailTemplatePageData> GetPageAsync(EmailTemplateContext context, CancellationToken cancellationToken = default)
    {
        var state = await ReadStateAsync(context.HotelId, cancellationToken).ConfigureAwait(false);
        FindPropertyLogo(context, state);
        var data = new EmailTemplatePageData
        {
            PropertyLogo = new EmailTemplatePropertyLogo
            {
                Found = context.PropertyLogoPath.Length > 0,
                Url = EmailTemplateRenderer.AssetUrl(context.PathBase, context.PropertyLogoPath),
                Warning = context.PropertyLogoWarning
            },
            Hotel = state.Hotel,
            Active = state.Brand is not null,
            Connected = EmailTemplateInfo.SendingConnected,
            TablesExist = state.TablesExist,
            Brand = EffectiveBrand(state, context),
            BrandDefault = EmailTemplateCatalog.DefaultBrand(state.Hotel),
            Policies = state.Policies,
            PolicyMax = EmailTemplateCatalog.PolicyMaxLength
        };
        data.Emails.AddRange(EmailTemplateCatalog.Emails);
        for (var i = 0; i < EmailTemplateCatalog.Samples.Count; i++)
        {
            data.Samples.Add(new EmailTemplateSample
            {
                Name = EmailTemplateCatalog.Samples[i].Name,
                About = EmailTemplateCatalog.Samples[i].About,
                Values = EmailTemplateRenderer.Values(state.Hotel, EmailTemplateCatalog.Sample(EmailTemplateCatalog.Emails[0], i, state.Hotel.Currency))
            });
        }
        data.TestTo = EmailTemplateHtml.IsEmail(context.User) ? context.User.Trim() : state.Hotel.Email;
        data.PicturesReachable = MailSite(context, state).Length > 0;
        data.From = Sender(state);
        foreach (var email in EmailTemplateCatalog.Emails)
        {
            data.Defaults[email.Key] = EmailTemplateCatalog.Default(email);
            if (state.Templates.TryGetValue(email.Key, out var saved)) data.Saved[email.Key] = CleanContent(saved, email);
        }
        return data;
    }

    /// <summary>The hotel starts using Email Templates as they stand (ORA wording, the starting header).</summary>
    public async Task<EmailTemplateResult> ActivateAsync(EmailTemplateContext context, CancellationToken cancellationToken = default)
    {
        var state = await ReadStateAsync(context.HotelId, cancellationToken).ConfigureAwait(false);
        if (!state.TablesExist) return EmailTemplateResult.Fail(TablesMissingMessage);
        if (state.Brand is null)
            await EnsureActiveAsync(context.HotelId, StoredBrand(EmailTemplateCatalog.DefaultBrand(state.Hotel), state.Hotel), Site(context.SiteUrl), context.User, cancellationToken).ConfigureAwait(false);
        return new EmailTemplateResult { Ok = true, Active = true, Message = "Email templates are now in use for " + state.Hotel.Name + "." };
    }

    public async Task<EmailTemplateResult> SaveTemplateAsync(EmailTemplateContext context, EmailTemplateSaveRequest request, CancellationToken cancellationToken = default)
    {
        var email = EmailTemplateCatalog.Find(request?.Key);
        if (email is null || request?.Content is null) return EmailTemplateResult.Fail("That email is not one of the emails ORA PMS sends.");

        var state = await ReadStateAsync(context.HotelId, cancellationToken).ConfigureAwait(false);
        if (!state.TablesExist) return EmailTemplateResult.Fail(TablesMissingMessage);

        var content = CleanContent(request.Content, email);
        var errors = Validate(email, content, state.Hotel);
        if (errors.Count > 0) return EmailTemplateResult.Invalid(errors);

        var isDefault = EmailTemplateCatalog.Same(content, EmailTemplateCatalog.Default(email));
        await EnsureActiveAsync(context.HotelId, StoredBrand(EmailTemplateCatalog.DefaultBrand(state.Hotel), state.Hotel), Site(context.SiteUrl), context.User, cancellationToken).ConfigureAwait(false);
        await WriteTemplateAsync(context.HotelId, email.Key, isDefault ? null : content, context.User, cancellationToken).ConfigureAwait(false);

        return new EmailTemplateResult
        {
            Ok = true,
            Active = true,
            Saved = isDefault ? null : content,
            // What a save changes depends on whether the sending services use the templates in this build.
            Message = !EmailTemplateInfo.SendingConnected
                ? (!email.Fixed && !content.On
                    ? "Saved, but \u201c" + email.Name + "\u201d is still sent: this page is not connected to the emails yet."
                    : "Saved. Real emails do not use it yet.")
                : !email.Fixed && !content.On
                    ? "Saved. \u201c" + email.Name + "\u201d is switched off and is not sent."
                    : "Saved. The next \u201c" + email.Name + "\u201d email goes out like this."
        };
    }

    public async Task<EmailTemplateResult> RestoreTemplateAsync(EmailTemplateContext context, string? key, CancellationToken cancellationToken = default)
    {
        var email = EmailTemplateCatalog.Find(key);
        if (email is null) return EmailTemplateResult.Fail("That email is not one of the emails ORA PMS sends.");

        var state = await ReadStateAsync(context.HotelId, cancellationToken).ConfigureAwait(false);
        if (!state.TablesExist) return EmailTemplateResult.Fail(TablesMissingMessage);

        // The words go back to the ORA default. The Sending settings are the hotel's own choice and stay.
        var fresh = EmailTemplateCatalog.Default(email);
        if (state.Templates.TryGetValue(email.Key, out var was))
        {
            var clean = CleanContent(was, email);
            fresh.On = clean.On; fresh.Copy = clean.Copy; fresh.Extra = clean.Extra;
        }
        var isDefault = EmailTemplateCatalog.Same(fresh, EmailTemplateCatalog.Default(email));
        await WriteTemplateAsync(context.HotelId, email.Key, isDefault ? null : fresh, context.User, cancellationToken).ConfigureAwait(false);

        return new EmailTemplateResult
        {
            Ok = true,
            Active = state.Brand is not null,
            Saved = isDefault ? null : fresh,
            Message = "\u201c" + email.Name + "\u201d is back on the ORA default."
        };
    }

    public async Task<EmailTemplateResult> SaveBrandAsync(EmailTemplateContext context, EmailTemplateBrandRequest request, CancellationToken cancellationToken = default)
    {
        if (request?.Brand is null) return EmailTemplateResult.Fail("Nothing to save.");
        var state = await ReadStateAsync(context.HotelId, cancellationToken).ConfigureAwait(false);
        if (!state.TablesExist) return EmailTemplateResult.Fail(TablesMissingMessage);

        FindPropertyLogo(context, state);
        var was = state.Brand is null ? null : EffectiveBrand(state, null);      // what is stored, checked (see EffectiveBrand)
        var b = request.Brand;
        var brand = new EmailTemplateBrand
        {
            Style = (b.Style ?? string.Empty).Trim().ToLowerInvariant(),
            Name = OneLine(b.Name, 60),
            Second = OneLine(b.Second, 70),
            Logo = (b.Logo ?? string.Empty).Trim().ToLowerInvariant(),
            Color = (b.Color ?? string.Empty).Trim(),
            Accent = (b.Accent ?? string.Empty).Trim(),
            BannerPath = was?.BannerPath ?? string.Empty
        };

        if (!EmailTemplateRenderer.Styles.Contains(brand.Style) || !EmailTemplateRenderer.LogoModes.Contains(brand.Logo) ||
            !EmailTemplateRenderer.IsColor(brand.Color) || !EmailTemplateRenderer.IsColor(brand.Accent))
            return EmailTemplateResult.Fail("The header could not be saved. Reload the page and try again.");

        var result = new EmailTemplateResult();
        var hasBand = brand.Style is "skyline" or "band" or "classic";

        // ---- the logo (only a header with a band shows one; the other styles leave the saved logo as it is).
        // An uploaded logo stays on file while the hotel shows its name instead, so switching back needs no new upload.
        // It is removed when another one replaces it or the hotel goes back to the property logo.
        var oldUpload = was is not null && IsOwnUpload(was.LogoPath, context.HotelId) ? was.LogoPath : string.Empty;
        if (!hasBand)
        {
            brand.Logo = was?.Logo ?? "name";
            brand.LogoPath = was?.LogoPath ?? string.Empty; brand.LogoWidth = was?.LogoWidth ?? 0; brand.LogoHeight = was?.LogoHeight ?? 0;
        }
        else if (brand.Logo == "upload")
        {
            if (IsOwnUpload(request.NewLogoPath, context.HotelId))
            {
                brand.LogoPath = request.NewLogoPath; brand.LogoWidth = request.NewLogoWidth; brand.LogoHeight = request.NewLogoHeight;
                if (oldUpload.Length > 0 && oldUpload != request.NewLogoPath) result.ReplacedPaths.Add(oldUpload);
            }
            else if (oldUpload.Length > 0) { brand.LogoPath = oldUpload; brand.LogoWidth = was!.LogoWidth; brand.LogoHeight = was.LogoHeight; }
            else return Invalid("head", "Upload a logo, or show the hotel name.");
        }
        else if (brand.Logo == "property")
        {
            if (string.IsNullOrWhiteSpace(context.PropertyLogoPath)) return Invalid("head", "No logo was found in Property Settings. Upload one here, or show the hotel name.");
            brand.LogoPath = context.PropertyLogoPath; brand.LogoWidth = context.PropertyLogoWidth; brand.LogoHeight = context.PropertyLogoHeight;
            if (oldUpload.Length > 0) result.ReplacedPaths.Add(oldUpload);
        }
        else if (oldUpload.Length > 0)
        {
            brand.LogoPath = oldUpload; brand.LogoWidth = was!.LogoWidth; brand.LogoHeight = was.LogoHeight;
        }
        if (hasBand && brand.Logo == "name" && brand.Name.Length == 0) return Invalid("head", "Enter the hotel name, or show the logo.");
        if (brand.Name.Length == 0) brand.Name = state.Hotel.Name;

        // ---- the banner
        if (IsOwnUpload(request.NewBannerPath, context.HotelId))
        {
            if (!string.IsNullOrEmpty(brand.BannerPath) && brand.BannerPath != request.NewBannerPath) result.ReplacedPaths.Add(brand.BannerPath);
            brand.BannerPath = request.NewBannerPath;
        }
        if (brand.Style == "banner" && string.IsNullOrWhiteSpace(brand.BannerPath)) return Invalid("head", "Upload a banner picture, or choose another style.");

        await WriteBrandAsync(context.HotelId, StoredBrand(brand, state.Hotel), Site(context.SiteUrl), context.User, cancellationToken).ConfigureAwait(false);

        result.Ok = true;
        result.Active = true;
        result.Brand = brand;
        result.Message = EmailTemplateInfo.SendingConnected
            ? "Header saved. Every email of " + state.Hotel.Name + " uses it."
            : "Header saved. Real emails do not use it yet.";
        return result;
    }

    public async Task<EmailTemplateResult> SavePoliciesAsync(EmailTemplateContext context, string? html, CancellationToken cancellationToken = default)
    {
        var state = await ReadStateAsync(context.HotelId, cancellationToken).ConfigureAwait(false);
        if (!state.TablesExist) return EmailTemplateResult.Fail(TablesMissingMessage);

        var clean = EmailTemplateHtml.CleanPolicies(html);
        var length = string.Concat(EmailTemplateHtml.Texts(EmailTemplateHtml.Parse(clean))).Length;
        if (length > EmailTemplateCatalog.PolicyMaxLength)
            return Invalid("policies", "This is too long for an email. Shorten it to " + EmailTemplateCatalog.PolicyMaxLength.ToString(CultureInfo.InvariantCulture) + " characters or fewer.");

        await WritePoliciesAsync(context.HotelId, clean, StoredBrand(EmailTemplateCatalog.DefaultBrand(state.Hotel), state.Hotel), Site(context.SiteUrl), context.User, cancellationToken).ConfigureAwait(false);
        return new EmailTemplateResult
        {
            Ok = true,
            Active = true,
            Policies = clean,
            Message = clean.Length == 0 ? "Policies removed. Emails go out without a policies part."
                : EmailTemplateInfo.SendingConnected ? "Policies saved. Every email that shows Hotel policies uses them."
                : "Policies saved. Real emails do not use them yet."
        };
    }

    public async Task<EmailTemplatePreviewResult> PreviewAsync(EmailTemplateContext context, EmailTemplatePreviewRequest request, CancellationToken cancellationToken = default)
    {
        var email = EmailTemplateCatalog.Find(request?.Key) ?? EmailTemplateCatalog.Emails[0];
        request ??= new EmailTemplatePreviewRequest();
        var state = await ReadStateAsync(context.HotelId, cancellationToken).ConfigureAwait(false);
        FindPropertyLogo(context, state);
        var content = CleanContent(request.Content ?? new EmailTemplateContent(), email);
        var data = EmailTemplateCatalog.Sample(email, request.Sample, state.Hotel.Currency);

        var brand = EffectiveBrand(state, context);
        if (request.Brand is not null) brand = DraftBrand(request.Brand, brand, state.Hotel, context);
        if (request.PendingLogo && brand.Logo == "upload")
        {
            brand.LogoPath = EmailTemplateRenderer.ArtFolder + "/pending.png";
            brand.LogoWidth = Math.Clamp(request.PendingLogoWidth, 0, 4000); brand.LogoHeight = Math.Clamp(request.PendingLogoHeight, 0, 4000);
        }
        if (request.PendingBanner) brand.BannerPath = EmailTemplateRenderer.ArtFolder + "/pending.png";
        var policies = request.Policies is null ? state.Policies : EmailTemplateHtml.CleanPolicies(request.Policies);

        var options = new EmailTemplateRenderOptions
        {
            Compact = request.Compact && !request.Raw,
            Raw = request.Raw,
            Mark = request.Mark && !request.Raw,
            LiveLinks = request.Raw,
            AssetBase = request.Raw ? context.SiteUrl : context.PathBase
        };

        var result = new EmailTemplatePreviewResult
        {
            Subject = request.Raw ? content.Subject : EmailTemplateRenderer.Subject(email, content, state.Hotel, data),
            From = Sender(state, email)
        };

        var guest = data.Fields.TryGetValue("GuestName", out var guestName) ? guestName : "Guest";
        var guestEmail = data.Fields.TryGetValue("GuestEmail", out var mail) ? mail : string.Empty;
        result.To = email.Hotel ? state.Hotel.Email : guest + " <" + guestEmail + ">";
        var on = email.Fixed || content.On;
        result.Copy = !on ? string.Empty
            : email.Hotel ? (EmailTemplateHtml.IsEmail(content.Extra) ? content.Extra : string.Empty)
            : content.Copy ? state.Hotel.Email : string.Empty;

        switch ((request.Part ?? string.Empty).Trim().ToLowerInvariant())
        {
            case "head":
                result.Html = EmailTemplateRenderer.HeadOnly(email, content, brand, state.Hotel, data, options);
                break;
            case "policies":
                result.Html = EmailTemplateRenderer.PoliciesOnly(policies, state.Hotel, options);
                break;
            default:
                var inner = EmailTemplateRenderer.Mail(email, content, brand, policies, state.Hotel, data, options);
                if (request.Raw)
                {
                    result.Html = EmailTemplateRenderer.Document(content.Subject, string.Empty, inner);
                    result.FileName = FileName(state.Hotel.Name + "-" + email.Name) + ".html";
                }
                else result.Html = inner;
                break;
        }
        return result;
    }

    public async Task<EmailTemplateResult> SendTestAsync(EmailTemplateContext context, EmailTemplateTestRequest request, CancellationToken cancellationToken = default)
    {
        var email = EmailTemplateCatalog.Find(request?.Key);
        if (email is null || request?.Content is null) return EmailTemplateResult.Fail("That email is not one of the emails ORA PMS sends.");

        var state = await ReadStateAsync(context.HotelId, cancellationToken).ConfigureAwait(false);
        FindPropertyLogo(context, state);
        var content = CleanContent(request.Content, email);
        var errors = Validate(email, content, state.Hotel);
        if (errors.Count > 0) return EmailTemplateResult.Invalid(errors);

        var to = (request.To ?? string.Empty).Trim();
        if (!EmailTemplateHtml.IsEmail(to)) return Invalid("to", "Enter one email address.");
        if (!AllowTest(context.HotelId)) return EmailTemplateResult.Fail("That is a lot of test emails. Wait a minute, then send the next one.");

        EmailTemplateSmtp? smtp;
        try { smtp = await ReadSmtpAsync(context.HotelId, cancellationToken).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Email Templates: the SMTP settings of hotel {HotelId} could not be read for a test email.", context.HotelId);
            return EmailTemplateResult.Fail("The hotel\u2019s email settings could not be read, so no test was sent.");
        }
        if (smtp is null || string.IsNullOrWhiteSpace(smtp.Host) || smtp.Port <= 0 || !EmailTemplateHtml.IsEmail(smtp.FromEmail))
            return EmailTemplateResult.Fail("This hotel has no email sender set up yet, so no test can be sent.");

        var data = EmailTemplateCatalog.Sample(email, request.Sample, state.Hotel.Currency);
        var site = MailSite(context, state);
        var brand = MailBrand(EffectiveBrand(state, context), site);
        var options = new EmailTemplateRenderOptions { LiveLinks = true, AssetBase = site };
        var subject = EmailTemplateRenderer.Subject(email, content, state.Hotel, data);
        var inner = EmailTemplateRenderer.Mail(email, content, brand, state.Policies, state.Hotel, data, options);
        var message = new EmailTemplateOutgoing
        {
            To = to,
            Subject = "[Test] " + subject,
            Html = EmailTemplateRenderer.Document(subject, Preheader(email, content, state.Hotel, data), inner)
        };

        try
        {
            await DeliverAsync(smtp, message, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Email Templates: test email for hotel {HotelId} was not accepted by the mail server.", context.HotelId);
            return EmailTemplateResult.Fail("The mail server did not accept the test email. Check the hotel\u2019s email settings.");
        }
        return new EmailTemplateResult { Ok = true, Active = state.Brand is not null, Message = "Test sent to " + to + "." };
    }

    // ================================================================== for the sending services

    /// <summary>
    /// What to send for this email of this hotel. Null = the hotel does not use Email Templates yet (or the
    /// email is unknown): the caller sends its built-in email. Send = false = the hotel switched this email off.
    /// </summary>
    public async Task<EmailTemplateMailPlan?> ComposeAsync(string hotelId, EmailTemplateMailData data, CancellationToken cancellationToken = default)
    {
        var email = EmailTemplateCatalog.Find(data?.Key);
        if (email is null || data is null || string.IsNullOrWhiteSpace(hotelId)) return null;

        var state = await ReadStateAsync(hotelId.Trim(), cancellationToken).ConfigureAwait(false);
        if (!state.TablesExist || state.Brand is null) return null;

        var content = state.Templates.TryGetValue(email.Key, out var saved) ? CleanContent(saved, email) : EmailTemplateCatalog.Default(email);
        if (!email.Fixed && !content.On) return new EmailTemplateMailPlan { Send = false };

        // The hotel notification of a provisional reservation keeps saying so, unless the hotel wrote its own subject.
        if (data.Provisional && email.ProvisionalSubject.Length > 0 && content.Subject == email.DefaultSubject)
            content.Subject = email.ProvisionalSubject;

        var subject = EmailTemplateRenderer.Subject(email, content, state.Hotel, data);
        if (subject.Length == 0) return null;

        var brand = MailBrand(EffectiveBrand(state, null), state.SiteUrl);
        var options = new EmailTemplateRenderOptions { LiveLinks = true, AssetBase = state.SiteUrl };
        var inner = EmailTemplateRenderer.Mail(email, content, brand, state.Policies, state.Hotel, data, options);

        var plan = new EmailTemplateMailPlan
        {
            Send = true,
            Subject = subject,
            Html = EmailTemplateRenderer.Document(subject, Preheader(email, content, state.Hotel, data), inner)
        };
        if (email.Hotel)
        {
            if (EmailTemplateHtml.IsEmail(content.Extra) && !string.Equals(content.Extra, state.Hotel.Email, StringComparison.OrdinalIgnoreCase))
                plan.Copies.Add(content.Extra);
        }
        else if (content.Copy && EmailTemplateHtml.IsEmail(state.Hotel.Email))
        {
            plan.Copies.Add(state.Hotel.Email);
        }
        return plan;
    }

    // ================================================================== rules shared by save, preview and send

    private const string TablesMissingMessage = "The Email Templates tables are not in the database yet. Run sql/EmailTemplates.sql first.";

    private static string Sender(EmailTemplateState state) =>
        state.SenderEmail.Length == 0 ? string.Empty
            : (state.SenderName.Length > 0 ? state.SenderName : state.Hotel.Name) + " <" + state.SenderEmail + ">";

    /// <summary>The BNBUK website's two emails go out under the name BNBUK, whatever the hotel's sender name is.</summary>
    private static string Sender(EmailTemplateState state, EmailTemplateDefinition email) =>
        !email.Key.StartsWith("bnb", StringComparison.Ordinal) ? Sender(state)
            : state.SenderEmail.Length == 0 ? "BNBUK" : "BNBUK <" + state.SenderEmail + ">";

    private static EmailTemplateResult Invalid(string box, string message) =>
        EmailTemplateResult.Invalid(new Dictionary<string, string> { [box] = message });

    private static string OneLine(string? value, int max)
    {
        var text = Regex.Replace((value ?? string.Empty).Replace('\u00a0', ' '), @"[\p{Cc}\p{Zl}\p{Zp}]+", " ").Trim();
        return text.Length <= max ? text : text[..max].TrimEnd();
    }

    private static string FileName(string value)
    {
        var name = Regex.Replace(value ?? string.Empty, "[^A-Za-z0-9_-]+", "-").Trim('-');
        return name.Length == 0 ? "email" : name.Length > 80 ? name[..80] : name;
    }

    /// <summary>A template exactly as it may be stored: trimmed, the message rebuilt, switches that an email does not have set to their only value.</summary>
    private static EmailTemplateContent CleanContent(EmailTemplateContent c, EmailTemplateDefinition email)
    {
        var url = (c.Url ?? string.Empty).Trim();
        var extra = (c.Extra ?? string.Empty).Trim();
        return new EmailTemplateContent
        {
            Subject = OneLine(c.Subject, 200),
            Title = OneLine(c.Title, 140),
            Body = EmailTemplateHtml.Clean(c.Body),
            Details = !email.BlockOptional || c.Details,
            Contact = c.Contact,
            Policies = c.Policies,
            Cta = OneLine(c.Cta, 48),
            Url = url.Length > 900 ? url[..900] : url,
            On = email.Fixed || c.On,
            Copy = !email.Hotel && c.Copy,
            Extra = email.Hotel ? (extra.Length > 120 ? extra[..120] : extra) : string.Empty
        };
    }

    /// <summary>The same checks the page makes before it lets a save go, made again here: the page is not trusted.</summary>
    private static Dictionary<string, string> Validate(EmailTemplateDefinition email, EmailTemplateContent c, EmailTemplateHotel hotel)
    {
        var errors = new Dictionary<string, string>();
        var allowed = EmailTemplateCatalog.FieldNames(email);

        string? FieldError(IEnumerable<string> texts)
        {
            var bad = new List<string>();
            var loose = false;
            foreach (var t in texts)
            {
                foreach (var m in EmailTemplateHtml.UnknownFields(t, allowed)) if (!bad.Contains(m)) bad.Add(m);
                if (EmailTemplateHtml.HasLooseBrackets(t)) loose = true;
            }
            if (bad.Count > 0) return string.Join(", ", bad) + (bad.Count > 1 ? " are not fields" : " is not a field") + " of this email. Use Insert field.";
            return loose ? "A field looks like {{GuestName}}. Use Insert field, or remove the loose brackets." : null;
        }

        if (email.Hotel && c.On && c.Extra.Length > 0)
        {
            if (!EmailTemplateHtml.IsEmail(c.Extra)) errors["extra"] = "Enter one email address, or leave this box empty.";
            else if (string.Equals(c.Extra, hotel.Email, StringComparison.OrdinalIgnoreCase)) errors["extra"] = "This is the hotel\u2019s own address. It already gets this email.";
        }

        if (c.Subject.Length == 0) errors["subject"] = "Enter a subject line.";
        else if (FieldError(new[] { c.Subject }) is { } subjectError) errors["subject"] = subjectError;

        if (c.Title.Length == 0) errors["title"] = "Enter a heading.";
        else if (FieldError(new[] { c.Title }) is { } titleError) errors["title"] = titleError;

        var texts = EmailTemplateHtml.Texts(EmailTemplateHtml.Parse(c.Body));
        var all = string.Concat(texts);
        if (string.IsNullOrWhiteSpace(all)) errors["body"] = "Write the message.";
        else if (FieldError(texts) is { } bodyError) errors["body"] = bodyError;
        else if (all.Length > EmailTemplateCatalog.MessageMaxLength) errors["body"] = "The message is too long. Keep it under 6,000 characters.";

        if (c.Cta.Length > 0 || c.Url.Length > 0)
        {
            if (c.Cta.Length == 0) errors["cta"] = "Enter the text on the button, or clear the address.";
            if (!EmailTemplateHtml.IsHttpsUrl(c.Url)) errors["url"] = "Enter a full address that starts with https://, or clear the button text.";
        }
        return errors;
    }

    /// <summary>Asks the controller where the hotel's property logo is under wwwroot (it knows the folder; this class does not).</summary>
    private static void FindPropertyLogo(EmailTemplateContext context, EmailTemplateState state)
    {
        if (context.FindPropertyLogo is null) return;
        var logo = context.FindPropertyLogo(state.Hotel.LogoStored) ?? new EmailTemplateLogoFile();
        context.PropertyLogoPath = logo.Path ?? string.Empty;
        context.PropertyLogoWidth = logo.Width;
        context.PropertyLogoHeight = logo.Height;
        context.PropertyLogoWarning = logo.Message ?? string.Empty;
    }

    /// <summary>The header in use: the hotel's own, or the one every hotel starts with.</summary>
    private static EmailTemplateBrand EffectiveBrand(EmailTemplateState state, EmailTemplateContext? context)
    {
        var saved = state.Brand;
        if (saved is null) return EmailTemplateCatalog.DefaultBrand(state.Hotel);
        // What is stored is checked again on the way out: a row changed by hand must not be able to put
        // anything but this hotel's own pictures, a known style and plain colours into an email.
        var ownLogo = IsOwnUpload(saved.LogoPath, state.Hotel.Id);
        var logo = EmailTemplateRenderer.LogoModes.Contains(saved.Logo) ? saved.Logo : "name";
        if (logo == "upload" && !ownLogo) logo = "name";
        var keepLogoPath = logo == "property" || ownLogo;
        var brand = new EmailTemplateBrand
        {
            Style = EmailTemplateRenderer.Styles.Contains(saved.Style) ? saved.Style : "skyline",
            Name = string.IsNullOrWhiteSpace(saved.Name) ? state.Hotel.Name : OneLine(saved.Name, 60),
            Second = OneLine(saved.Second, 70),
            Logo = logo,
            LogoPath = keepLogoPath ? saved.LogoPath ?? string.Empty : string.Empty,
            LogoWidth = keepLogoPath ? Math.Clamp(saved.LogoWidth, 0, 4000) : 0,
            LogoHeight = keepLogoPath ? Math.Clamp(saved.LogoHeight, 0, 4000) : 0,
            BannerPath = IsOwnUpload(saved.BannerPath, state.Hotel.Id) ? saved.BannerPath : string.Empty,
            Color = EmailTemplateRenderer.IsColor(saved.Color) ? saved.Color : "#174847",
            Accent = EmailTemplateRenderer.IsColor(saved.Accent) ? saved.Accent : "#cdb07b"
        };
        // On the page the property logo is the one in Property Settings right now, not the one it was at the last save.
        if (brand.Logo == "property" && context is not null && !string.IsNullOrWhiteSpace(context.PropertyLogoPath))
        {
            brand.LogoPath = context.PropertyLogoPath; brand.LogoWidth = context.PropertyLogoWidth; brand.LogoHeight = context.PropertyLogoHeight;
        }
        return brand;
    }

    /// <summary>The header being tried out in the dialog. Paths never come from the browser.</summary>
    private static EmailTemplateBrand DraftBrand(EmailTemplateBrand draft, EmailTemplateBrand saved, EmailTemplateHotel hotel, EmailTemplateContext context)
    {
        var style = (draft.Style ?? string.Empty).Trim().ToLowerInvariant();
        var logo = (draft.Logo ?? string.Empty).Trim().ToLowerInvariant();
        var brand = new EmailTemplateBrand
        {
            Style = EmailTemplateRenderer.Styles.Contains(style) ? style : saved.Style,
            Name = OneLine(draft.Name, 60),
            Second = OneLine(draft.Second, 70),
            Logo = EmailTemplateRenderer.LogoModes.Contains(logo) ? logo : saved.Logo,
            BannerPath = saved.BannerPath,
            Color = EmailTemplateRenderer.IsColor(draft.Color) ? draft.Color : saved.Color,
            Accent = EmailTemplateRenderer.IsColor(draft.Accent) ? draft.Accent : saved.Accent
        };
        if (brand.Logo == "property")
        {
            brand.LogoPath = context.PropertyLogoPath; brand.LogoWidth = context.PropertyLogoWidth; brand.LogoHeight = context.PropertyLogoHeight;
        }
        else if (brand.Logo == "upload" && IsOwnUpload(saved.LogoPath, context.HotelId))
        {
            brand.LogoPath = saved.LogoPath; brand.LogoWidth = saved.LogoWidth; brand.LogoHeight = saved.LogoHeight;
        }
        return brand;
    }

    /// <summary>
    /// The header for a real email. Its pictures are loaded from the site's public address: where that is not
    /// known, the header falls back to the hotel's name on a plain band, which needs no picture.
    /// </summary>
    private static EmailTemplateBrand MailBrand(EmailTemplateBrand brand, string? siteUrl)
    {
        if (IsPublicSite(siteUrl)) return brand;
        var copy = new EmailTemplateBrand
        {
            Style = brand.Style is "skyline" or "banner" ? "band" : brand.Style, Name = brand.Name, Second = brand.Second,
            Logo = "name", Color = brand.Color, Accent = brand.Accent
        };
        return copy;
    }

    /// <summary>
    /// True for an address a guest's mail program can load pictures from. "localhost", a bare machine name and
    /// private or loopback IP addresses are not: a page opened that way must never become the address that
    /// real emails point at.
    /// </summary>
    public static bool IsPublicSite(string? siteUrl)
    {
        if (!Uri.TryCreate((siteUrl ?? string.Empty).Trim(), UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) return false;
        var host = uri.Host.Trim('[', ']');
        if (host.Length == 0 || uri.IsLoopback) return false;
        if (IPAddress.TryParse(host, out var ip))
        {
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            if (IPAddress.IsLoopback(ip) || ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6UniqueLocal) return false;
            if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            {
                var b = ip.GetAddressBytes();
                if (b[0] == 10 || b[0] == 127 || b[0] == 0 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
                    (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] >= 64 && b[1] <= 127))
                    return false;
            }
            return true;
        }
        if (!host.Contains('.')) return false;                                          // a machine name on the local network
        foreach (var ending in new[] { ".localhost", ".local", ".internal", ".lan", ".test", ".invalid" })
            if (host.EndsWith(ending, StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    /// <summary>Where a test email loads its pictures from: this request's address when it is public, else the one saved for the hotel, else nowhere.</summary>
    private static string MailSite(EmailTemplateContext context, EmailTemplateState state) =>
        IsPublicSite(context.SiteUrl) ? context.SiteUrl.Trim().TrimEnd('/')
            : IsPublicSite(state.SiteUrl) ? state.SiteUrl.Trim().TrimEnd('/') : string.Empty;

    /// <summary>The header as the table keeps it: a name equal to the hotel's is kept empty, so it follows the hotel if it is renamed.</summary>
    private static EmailTemplateBrand StoredBrand(EmailTemplateBrand brand, EmailTemplateHotel hotel) => new()
    {
        Style = brand.Style, Name = brand.Name == hotel.Name ? string.Empty : brand.Name, Second = brand.Second, Logo = brand.Logo,
        LogoPath = brand.LogoPath, LogoWidth = brand.LogoWidth, LogoHeight = brand.LogoHeight,
        BannerPath = brand.BannerPath, Color = brand.Color, Accent = brand.Accent
    };

    /// <summary>True for a picture this module stored for this hotel. Any other path is ignored.</summary>
    private static bool IsOwnUpload(string? path, string hotelId)
    {
        var value = path ?? string.Empty;
        return value.StartsWith(UploadFolder + SafeFolder(hotelId) + "/", StringComparison.Ordinal) &&
            Regex.IsMatch(value[(UploadFolder.Length + SafeFolder(hotelId).Length + 1)..], @"^(logo|banner)-[0-9]{14}-[0-9a-f]{8}\.(png|jpg)$", RegexOptions.CultureInvariant);
    }

    /// <summary>The hotel id as a folder name: letters, digits, "-" and "_" only.</summary>
    public static string SafeFolder(string? hotelId)
    {
        var name = Regex.Replace((hotelId ?? string.Empty).Trim(), "[^A-Za-z0-9_-]", "_");
        return name.Length == 0 ? "_" : name.Length > 50 ? name[..50] : name;
    }

    /// <summary>The first words of the email, shown by inboxes beside the subject.</summary>
    private static string Preheader(EmailTemplateDefinition email, EmailTemplateContent content, EmailTemplateHotel hotel, EmailTemplateMailData data) =>
        EmailTemplateHtml.FillPlain(content.Title, EmailTemplateCatalog.FieldNames(email), EmailTemplateRenderer.Values(hotel, data));

    private static bool AllowTest(string hotelId)
    {
        var now = DateTime.UtcNow;
        var queue = TestLog.GetOrAdd(hotelId ?? string.Empty, _ => new Queue<DateTime>());
        lock (queue)
        {
            while (queue.Count > 0 && now - queue.Peek() > TimeSpan.FromMinutes(1)) queue.Dequeue();
            if (queue.Count >= TestsPerMinute) return false;
            queue.Enqueue(now);
            return true;
        }
    }

    // ================================================================== the database (overridden only by the test host)

    private static string Text(SqlDataReader reader, string column)
    {
        var value = reader[column];
        return value is null || value == DBNull.Value ? string.Empty : (Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty).Trim();
    }

    private static bool Flag(SqlDataReader reader, string column)
    {
        var value = reader[column];
        if (value is bool b) return b;
        var text = value is null || value == DBNull.Value ? string.Empty : (Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty).Trim();
        return text == "1" || text.Equals("true", StringComparison.OrdinalIgnoreCase);
    }

    private static int Number(SqlDataReader reader, string column) =>
        int.TryParse(Text(reader, column), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;

    private SqlCommand Command(SqlConnection connection, string sql) => new(sql, connection) { CommandTimeout = CommandTimeoutSeconds };

    /// <summary>Hotel, sender, header, policies and saved templates of one hotel.</summary>
    protected virtual async Task<EmailTemplateState> ReadStateAsync(string hotelId, CancellationToken cancellationToken)
    {
        var state = new EmailTemplateState();
        state.Hotel.Id = hotelId;

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using (var cmd = Command(connection, @"
SELECT TOP (1) name, email, address, phone_no, city, currency, logo
FROM dbo.HotelsSignUpTB
WHERE CONVERT(varchar(50), hotel_id) = @hotel;"))
        {
            cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var name = Text(reader, "name");
                state.Hotel.Name = name.Length > 0 ? name : "Hotel";
                state.Hotel.Email = Text(reader, "email");
                state.Hotel.Address = Text(reader, "address");
                state.Hotel.Phone = Text(reader, "phone_no");
                state.Hotel.City = Text(reader, "city");
                state.Hotel.Currency = CurrencyCode(Text(reader, "currency"));
                state.Hotel.LogoStored = Text(reader, "logo");
            }
        }

        // The sender is only shown on the page (From line). A hotel without one still gets its page.
        try
        {
            await using var cmd = Command(connection, @"
SELECT TOP (1) FromEmail, FromName
FROM dbo.EmailSettingsTB
WHERE IsActive = 1 AND hotel_id IN (@hotel, '-1')
ORDER BY CASE WHEN hotel_id = @hotel THEN 0 ELSE 1 END, ID DESC;");
            cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                state.SenderEmail = Text(reader, "FromEmail");
                state.SenderName = Text(reader, "FromName");
            }
        }
        catch (SqlException ex)
        {
            _logger.LogWarning(ex, "Email Templates: the sender of hotel {HotelId} could not be read.", hotelId);
        }

        try
        {
            await using var cmd = Command(connection, @"
SELECT TOP (1) header_style, hotel_name, second_line, logo_mode, logo_path, logo_w, logo_h, banner_path,
       brand_color, accent_color, policies_html, site_url
FROM dbo.EmailBrandTB
WHERE hotel_id = @hotel;

SELECT email_key, subject, heading, body_html, show_details, show_contact, show_policies,
       button_text, button_url, is_on, copy_to_hotel, extra_to
FROM dbo.EmailTemplateTB
WHERE hotel_id = @hotel;");
            cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                state.Brand = new EmailTemplateBrand
                {
                    Style = Text(reader, "header_style"), Name = Text(reader, "hotel_name"), Second = Text(reader, "second_line"),
                    Logo = Text(reader, "logo_mode"), LogoPath = Text(reader, "logo_path"), LogoWidth = Number(reader, "logo_w"),
                    LogoHeight = Number(reader, "logo_h"), BannerPath = Text(reader, "banner_path"),
                    Color = Text(reader, "brand_color"), Accent = Text(reader, "accent_color")
                };
                state.Policies = EmailTemplateHtml.CleanPolicies(Text(reader, "policies_html"));
                state.SiteUrl = Text(reader, "site_url");
            }
            if (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    state.Templates[Text(reader, "email_key")] = new EmailTemplateContent
                    {
                        Subject = Text(reader, "subject"), Title = Text(reader, "heading"), Body = Text(reader, "body_html"),
                        Details = Flag(reader, "show_details"), Contact = Flag(reader, "show_contact"), Policies = Flag(reader, "show_policies"),
                        Cta = Text(reader, "button_text"), Url = Text(reader, "button_url"), On = Flag(reader, "is_on"),
                        Copy = Flag(reader, "copy_to_hotel"), Extra = Text(reader, "extra_to")
                    };
                }
            }
        }
        catch (SqlException ex) when (ex.Number == 208)
        {
            // "Invalid object name": the SQL script of this module has not been run on this database yet.
            state.TablesExist = false;
            state.Brand = null;
            state.Templates.Clear();
        }
        return state;
    }

    private static string CurrencyCode(string raw)
    {
        var s = (raw ?? string.Empty).Trim().ToUpperInvariant();
        return s switch { "\u00a3" or "GBP" => "GBP", "$" or "USD" => "USD", "\u20ac" or "EUR" => "EUR", "\u20a8" or "PKR" => "PKR", _ => s.Length == 3 && s.All(char.IsLetter) ? s : "GBP" };
    }

    private const string InsertBrandSql = @"
    INSERT INTO dbo.EmailBrandTB
        (hotel_id, header_style, hotel_name, second_line, logo_mode, logo_path, logo_w, logo_h, banner_path,
         brand_color, accent_color, policies_html, site_url, updated_at, updated_by)
    VALUES
        (@hotel, @style, @name, @second, @logo, @logoPath, @logoW, @logoH, @banner,
         @color, @accent, @policies, @site, GETUTCDATE(), @user);";

    private static void AddBrand(SqlCommand cmd, string hotelId, EmailTemplateBrand brand, string policies, string siteUrl, string user)
    {
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@style", SqlDbType.VarChar, 20).Value = brand.Style;
        cmd.Parameters.Add("@name", SqlDbType.NVarChar, 60).Value = brand.Name ?? string.Empty;
        cmd.Parameters.Add("@second", SqlDbType.NVarChar, 70).Value = brand.Second ?? string.Empty;
        cmd.Parameters.Add("@logo", SqlDbType.VarChar, 10).Value = brand.Logo;
        cmd.Parameters.Add("@logoPath", SqlDbType.NVarChar, 260).Value = brand.LogoPath ?? string.Empty;
        cmd.Parameters.Add("@logoW", SqlDbType.Int).Value = brand.LogoWidth;
        cmd.Parameters.Add("@logoH", SqlDbType.Int).Value = brand.LogoHeight;
        cmd.Parameters.Add("@banner", SqlDbType.NVarChar, 260).Value = brand.BannerPath ?? string.Empty;
        cmd.Parameters.Add("@color", SqlDbType.VarChar, 7).Value = brand.Color;
        cmd.Parameters.Add("@accent", SqlDbType.VarChar, 7).Value = brand.Accent;
        cmd.Parameters.Add("@policies", SqlDbType.NVarChar, -1).Value = policies ?? string.Empty;
        cmd.Parameters.Add("@site", SqlDbType.NVarChar, 200).Value = Site(siteUrl);
        cmd.Parameters.Add("@user", SqlDbType.NVarChar, 100).Value = Short(user, 100);
    }

    private static string Site(string? siteUrl)
    {
        var value = (siteUrl ?? string.Empty).Trim().TrimEnd('/');
        return IsPublicSite(value) && value.Length <= 200 ? value : string.Empty;
    }

    private static string Short(string? value, int max)
    {
        var text = (value ?? string.Empty).Trim();
        return text.Length <= max ? text : text[..max];
    }

    /// <summary>Makes the hotel's row if it has none (from then on its emails use Email Templates) and keeps the site address current.</summary>
    protected virtual async Task EnsureActiveAsync(string hotelId, EmailTemplateBrand defaults, string siteUrl, string user, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = Command(connection, @"
IF NOT EXISTS (SELECT 1 FROM dbo.EmailBrandTB WITH (UPDLOCK, HOLDLOCK) WHERE hotel_id = @hotel)
BEGIN" + InsertBrandSql + @"
END
ELSE IF @site <> N''
    UPDATE dbo.EmailBrandTB SET site_url = @site WHERE hotel_id = @hotel AND site_url <> @site;");
        AddBrand(cmd, hotelId, defaults, string.Empty, siteUrl, user);
        await ExecuteOnceAsync(cmd, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Saves the header. The policies are not touched.</summary>
    protected virtual async Task WriteBrandAsync(string hotelId, EmailTemplateBrand brand, string siteUrl, string user, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = Command(connection, @"
UPDATE dbo.EmailBrandTB
SET header_style = @style, hotel_name = @name, second_line = @second, logo_mode = @logo, logo_path = @logoPath,
    logo_w = @logoW, logo_h = @logoH, banner_path = @banner, brand_color = @color, accent_color = @accent,
    site_url = CASE WHEN @site <> N'' THEN @site ELSE site_url END, updated_at = GETUTCDATE(), updated_by = @user
WHERE hotel_id = @hotel;
IF @@ROWCOUNT = 0
BEGIN" + InsertBrandSql + @"
END");
        AddBrand(cmd, hotelId, brand, string.Empty, siteUrl, user);
        await ExecuteOnceAsync(cmd, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Saves the policies. The header is not touched (a hotel with no row yet gets the starting header).</summary>
    protected virtual async Task WritePoliciesAsync(string hotelId, string policiesHtml, EmailTemplateBrand defaults, string siteUrl, string user, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = Command(connection, @"
UPDATE dbo.EmailBrandTB
SET policies_html = @policies, site_url = CASE WHEN @site <> N'' THEN @site ELSE site_url END,
    updated_at = GETUTCDATE(), updated_by = @user
WHERE hotel_id = @hotel;
IF @@ROWCOUNT = 0
BEGIN" + InsertBrandSql + @"
END");
        AddBrand(cmd, hotelId, defaults, policiesHtml, siteUrl, user);
        await ExecuteOnceAsync(cmd, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Saves one email's template, or removes it (content = null: the email is back on the ORA default).</summary>
    protected virtual async Task WriteTemplateAsync(string hotelId, string key, EmailTemplateContent? content, string user, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        if (content is null)
        {
            await using var delete = Command(connection, "DELETE FROM dbo.EmailTemplateTB WHERE hotel_id = @hotel AND email_key = @key;");
            delete.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
            delete.Parameters.Add("@key", SqlDbType.VarChar, 30).Value = key;
            await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        await using var cmd = Command(connection, @"
UPDATE dbo.EmailTemplateTB
SET subject = @subject, heading = @heading, body_html = @body, show_details = @details, show_contact = @contact,
    show_policies = @policies, button_text = @cta, button_url = @url, is_on = @on, copy_to_hotel = @copy,
    extra_to = @extra, updated_at = GETUTCDATE(), updated_by = @user
WHERE hotel_id = @hotel AND email_key = @key;
IF @@ROWCOUNT = 0
    INSERT INTO dbo.EmailTemplateTB
        (hotel_id, email_key, subject, heading, body_html, show_details, show_contact, show_policies,
         button_text, button_url, is_on, copy_to_hotel, extra_to, updated_at, updated_by)
    VALUES
        (@hotel, @key, @subject, @heading, @body, @details, @contact, @policies,
         @cta, @url, @on, @copy, @extra, GETUTCDATE(), @user);");
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        cmd.Parameters.Add("@key", SqlDbType.VarChar, 30).Value = key;
        cmd.Parameters.Add("@subject", SqlDbType.NVarChar, 200).Value = content.Subject;
        cmd.Parameters.Add("@heading", SqlDbType.NVarChar, 140).Value = content.Title;
        cmd.Parameters.Add("@body", SqlDbType.NVarChar, -1).Value = content.Body;
        cmd.Parameters.Add("@details", SqlDbType.Bit).Value = content.Details;
        cmd.Parameters.Add("@contact", SqlDbType.Bit).Value = content.Contact;
        cmd.Parameters.Add("@policies", SqlDbType.Bit).Value = content.Policies;
        cmd.Parameters.Add("@cta", SqlDbType.NVarChar, 48).Value = content.Cta;
        cmd.Parameters.Add("@url", SqlDbType.NVarChar, 900).Value = content.Url;
        cmd.Parameters.Add("@on", SqlDbType.Bit).Value = content.On;
        cmd.Parameters.Add("@copy", SqlDbType.Bit).Value = content.Copy;
        cmd.Parameters.Add("@extra", SqlDbType.NVarChar, 120).Value = content.Extra;
        cmd.Parameters.Add("@user", SqlDbType.NVarChar, 100).Value = Short(user, 100);
        await ExecuteOnceAsync(cmd, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Runs an "update, else insert" command. Two saves at the same moment can both try the insert: the loser simply runs again and updates.</summary>
    private static async Task ExecuteOnceAsync(SqlCommand cmd, CancellationToken cancellationToken)
    {
        try
        {
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (SqlException ex) when (ex.Number is 2601 or 2627)
        {
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The hotel's SMTP settings, read the way the sending services read them (hotel row, else the global one).</summary>
    protected virtual async Task<EmailTemplateSmtp?> ReadSmtpAsync(string hotelId, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = Command(connection, @"
SELECT TOP (1) FromEmail, FromName, SmtpHost, SmtpPort, UseSsl, SmtpUser, SmtpPassEnc
FROM dbo.EmailSettingsTB
WHERE IsActive = 1 AND hotel_id IN (@hotel, '-1')
ORDER BY CASE WHEN hotel_id = @hotel THEN 0 ELSE 1 END, ID DESC;");
        cmd.Parameters.Add("@hotel", SqlDbType.VarChar, 50).Value = hotelId;
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;

        var protectedPassword = Text(reader, "SmtpPassEnc");
        // Stored with Windows DPAPI (machine scope) by the Email Settings page; the same entropy as the sending services.
        var password = protectedPassword.Length == 0 ? string.Empty : Encoding.UTF8.GetString(ProtectedData.Unprotect(
            Convert.FromBase64String(protectedPassword), Encoding.UTF8.GetBytes("ORA_PMS_EMAIL_SETTINGS_V1"), DataProtectionScope.LocalMachine));
        return new EmailTemplateSmtp
        {
            FromEmail = Text(reader, "FromEmail"), FromName = Text(reader, "FromName"), Host = Text(reader, "SmtpHost"),
            Port = Number(reader, "SmtpPort"), Ssl = Flag(reader, "UseSsl"), User = Text(reader, "SmtpUser"), Password = password
        };
    }

    /// <summary>Hands one message to the hotel's mail server.</summary>
    protected virtual async Task DeliverAsync(EmailTemplateSmtp smtp, EmailTemplateOutgoing message, CancellationToken cancellationToken)
    {
        using var mail = new MailMessage
        {
            From = new MailAddress(smtp.FromEmail, string.IsNullOrWhiteSpace(smtp.FromName) ? smtp.FromEmail : smtp.FromName),
            Subject = message.Subject,
            Body = message.Html,
            IsBodyHtml = true,
            BodyEncoding = Encoding.UTF8,
            SubjectEncoding = Encoding.UTF8
        };
        mail.To.Add(new MailAddress(message.To));
        using var client = new SmtpClient(smtp.Host, smtp.Port)
        {
            EnableSsl = smtp.Ssl,
            UseDefaultCredentials = false,
            Credentials = new NetworkCredential(smtp.User, smtp.Password),
            DeliveryMethod = SmtpDeliveryMethod.Network,
            Timeout = 30000
        };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        await client.SendMailAsync(mail, timeout.Token).ConfigureAwait(false);
    }
}

/// <summary>
/// The emails ORA PMS sends by itself, with the wording they have today. The page, the preview and the
/// sending services all read the same list, so an email cannot have one set of fields here and another there.
/// </summary>
public static class EmailTemplateCatalog
{
    public const int PolicyMaxLength = 1200;
    public const int MessageMaxLength = 6000;

    private static readonly string[] HotelFields = { "HotelName", "HotelCity", "HotelAddress", "HotelPhone", "HotelEmail" };

    private static readonly Dictionary<string, string> Labels = new(StringComparer.Ordinal)
    {
        ["GuestName"] = "Guest name", ["ReservationId"] = "Booking reference", ["StayDates"] = "Stay dates",
        ["GrandTotal"] = "Total amount", ["AmountDue"] = "Amount to pay", ["PayBy"] = "Pay-by date",
        ["CheckInDate"] = "Check-in date", ["CheckInTime"] = "Check-in time", ["RoomNo"] = "Room number",
        ["RoomType"] = "Room type", ["GuestEmail"] = "Guest email", ["GuestPhone"] = "Guest phone",
        ["ArrivalDate"] = "Arrival date", ["DepartureDate"] = "Departure date", ["BookingSource"] = "Booking source",
        ["HotelName"] = "Hotel name", ["HotelCity"] = "Hotel city", ["HotelAddress"] = "Hotel address",
        ["HotelPhone"] = "Hotel phone", ["HotelEmail"] = "Hotel email"
    };

    private const string Sign = "Warm regards,\n{{HotelName}} Team";

    public static readonly IReadOnlyList<EmailTemplateDefinition> Emails = new[]
    {
        Define("booking", "To the guest", "Booking confirmed", "CalendarCheck", "Sent by itself when a reservation is created", "the guest", false, false,
            new[] { "GuestName", "ReservationId", "StayDates", "GrandTotal" }, true,
            "booking", "Booking details box", true, "booking reference, stay dates, total and the rooms",
            "Your booking is confirmed at {{HotelName}} \u2013 {{ReservationId}}", "", "Your stay is booked.",
            "Hello {{GuestName}},\n\nYour reservation is confirmed. We look forward to welcoming you. Your booking details are shown below.\n\n" + Sign),
        Define("provisional", "To the guest", "Provisional reservation", "CalendarClock", "Sent by itself when a provisional reservation is created", "the guest", false, false,
            new[] { "GuestName", "ReservationId", "StayDates", "GrandTotal" }, true,
            "booking", "Booking details box", true, "booking reference, stay dates, total and the rooms",
            "Provisional reservation at {{HotelName}} \u2013 {{ReservationId}}", "", "We have your request.",
            "Hello {{GuestName}},\n\nYour provisional reservation has been received. Please refer to your booking arrangements for the next steps.\n\n" + Sign),
        Define("payment", "To the guest", "Payment link", "CreditCard", "Sent when staff press Send payment link", "the guest", false, true,
            new[] { "ReservationId", "AmountDue", "PayBy" }, true,
            "payment", "", false, "the amount to pay, the pay-by date, the secure Pay button and the card-safety note",
            "Payment Link - Reservation {{ReservationId}}", "", "Complete your payment.",
            "Please complete the outstanding payment for reservation {{ReservationId}} using the secure checkout link below.\n\n" + Sign),
        Define("welcome", "To the guest", "Check-in details", "DoorOpen", "Sent by itself when the guest is checked in", "the guest", false, false,
            new[] { "GuestName", "CheckInDate", "CheckInTime", "RoomNo", "RoomType" }, true,
            "welcome", "Check-in details box", true, "check-in date and time, room number and room type",
            "Check-in Details", "", "Welcome to your stay.",
            "Welcome, {{GuestName}}.\n\nWe look forward to hosting you at {{HotelName}}. Here are your check-in details.\n\nWe wish you a comfortable and pleasant stay.\n\nWarm regards,\n{{HotelName}}"),
        Define("checkout", "To the guest", "Thank you after check-out", "Heart", "Sent by itself when the last room is checked out", "the guest", false, false,
            new[] { "GuestName" }, true,
            "checkout", "", false, "the Leave a review button, only when the booking has a review link",
            "How was your stay at {{HotelName}}?", "", "Until next time.",
            "Dear {{GuestName}},\n\nThank you for choosing {{HotelName}}. We hope your stay was comfortable and memorable.\n\nWe hope to welcome you again soon.\n\nWarm regards,\n{{HotelName}}"),
        Define("hotel", "To the hotel", "New reservation", "BellRing", "Sent by itself when a reservation is created", "the hotel\u2019s own address", true, false,
            new[] { "GuestName", "GuestEmail", "GuestPhone", "ReservationId", "StayDates", "GrandTotal", "HotelName" }, false,
            "hotel", "Reservation details box", true, "booking reference, stay dates, total, guest contact and the rooms with room numbers",
            "New Reservation - {{GuestName}} - {{ReservationId}}", "New Provisional Reservation - {{GuestName}} - {{ReservationId}}", "A new booking has arrived.",
            "A new reservation has been recorded. Below is the information available in ORA PMS."),
        Define("bnbguest", "BNBUK website bookings", "Booking confirmed", "Globe", "Sent by itself when a booking arrives from the BNBUK website", "the guest", false, false,
            new[] { "GuestName", "ReservationId", "ArrivalDate", "DepartureDate" }, true,
            "bnb", "Booking details box", true, "booking reference, arrival and departure dates, the rooms and the paid amount",
            "Your booking has been confirmed at {{HotelName}}", "", "Booking Confirmation",
            "Dear {{GuestName}},\n\nYour booking is confirmed. Your details are shown below.\n\nWarm regards,\n{{HotelName}}"),
        Define("bnbhotel", "BNBUK website bookings", "New booking", "Inbox", "Sent by itself when a booking arrives from the BNBUK website", "the hotel\u2019s own address", true, false,
            new[] { "GuestName", "GuestEmail", "GuestPhone", "ReservationId", "ArrivalDate", "DepartureDate", "BookingSource", "HotelName" }, false,
            "bnbhotel", "Booking details box", true, "booking reference, booking source, guest contact, dates, the rooms and the paid amount",
            "New Booking Received - {{GuestName}} - {{ReservationId}}", "", "New Booking",
            "A new booking has been received. The details are shown below.")
    };

    private static EmailTemplateDefinition Define(string key, string group, string name, string icon, string when, string to, bool hotel, bool isFixed,
        string[] fields, bool withHotelFields, string blockKind, string blockName, bool blockOptional, string blockAuto,
        string subject, string provisionalSubject, string title, string body)
    {
        var def = new EmailTemplateDefinition
        {
            Key = key, Group = group, Name = name, Icon = icon, When = when, To = to, Hotel = hotel, Fixed = isFixed,
            BlockKind = blockKind, BlockName = blockName, BlockOptional = blockOptional, BlockAuto = blockAuto,
            DefaultSubject = subject, ProvisionalSubject = provisionalSubject, DefaultTitle = title, DefaultBody = body
        };
        foreach (var f in withHotelFields ? fields.Concat(HotelFields) : fields)
            def.Fields.Add(new EmailTemplateField { Key = f, Label = Labels[f] });
        return def;
    }

    public static EmailTemplateDefinition? Find(string? key) =>
        Emails.FirstOrDefault(e => string.Equals(e.Key, (key ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>The field names an email may use.</summary>
    public static HashSet<string> FieldNames(EmailTemplateDefinition email) =>
        new(email.Fields.Select(f => f.Key), StringComparer.Ordinal);

    /// <summary>The ORA default of an email: today's wording, every box shown, sent, no copies.</summary>
    public static EmailTemplateContent Default(EmailTemplateDefinition email) => new()
    {
        Subject = email.DefaultSubject,
        Title = email.DefaultTitle,
        Body = EmailTemplateHtml.FromPlainText(email.DefaultBody),
        Details = true,
        Contact = true,
        Policies = !email.Hotel,
        Cta = string.Empty,
        Url = string.Empty,
        On = true,
        Copy = false,
        Extra = string.Empty
    };

    /// <summary>True when the words (not the sending settings) are the ORA default.</summary>
    public static bool SameWords(EmailTemplateContent a, EmailTemplateContent b) =>
        a.Subject == b.Subject && a.Title == b.Title && a.Body == b.Body && a.Details == b.Details &&
        a.Contact == b.Contact && a.Policies == b.Policies && a.Cta == b.Cta && a.Url == b.Url;

    public static bool Same(EmailTemplateContent a, EmailTemplateContent b) =>
        SameWords(a, b) && a.On == b.On && a.Copy == b.Copy && a.Extra == b.Extra;

    /// <summary>The header a hotel starts with.</summary>
    public static EmailTemplateBrand DefaultBrand(EmailTemplateHotel hotel) => new()
    {
        Style = "skyline", Name = hotel.Name, Second = hotel.City, Logo = "name",
        LogoPath = string.Empty, BannerPath = string.Empty, Color = "#174847", Accent = "#cdb07b"
    };

    public static readonly IReadOnlyList<EmailTemplateSample> Samples = new[]
    {
        new EmailTemplateSample { Name = "Amelia Hart", About = "3 nights, 1 room" },
        new EmailTemplateSample { Name = "Oliver Bennett", About = "2 nights, 2 rooms" }
    };

    /// <summary>An invented booking for the preview and for "Send test". Nothing in it comes from a real guest.</summary>
    public static EmailTemplateMailData Sample(EmailTemplateDefinition email, int index, string currency)
    {
        var cur = string.IsNullOrWhiteSpace(currency) ? "GBP" : currency.Trim();
        var data = new EmailTemplateMailData { Key = email.Key };
        if (index == 1)
        {
            data.Set("GuestName", "Oliver Bennett").Set("ReservationId", "104911")
                .Set("StayDates", "05 Feb 2027 \u2013 07 Feb 2027").Set("GrandTotal", cur + " 610.00")
                .Set("AmountDue", cur + " 610.00").Set("PayBy", "01 Feb 2027 12:00")
                .Set("CheckInDate", "05/02/2027").Set("CheckInTime", "14:30").Set("RoomNo", "112, 305")
                .Set("RoomType", "Standard Twin, Family Suite").Set("GuestEmail", "o.bennett@mail.example")
                .Set("GuestPhone", "+44 7700 900456").Set("ArrivalDate", "05/02/2027").Set("DepartureDate", "07/02/2027")
                .Set("BookingSource", "BNBUK website").Set("PaidAmount", cur + " 610.00");
            data.Rooms.Add(new EmailTemplateRoomLine { Name = "Standard Twin", Plan = "Room only", Rooms = "112" });
            data.Rooms.Add(new EmailTemplateRoomLine { Name = "Family Suite", Plan = "Half board", Rooms = "305" });
        }
        else
        {
            data.Set("GuestName", "Amelia Hart").Set("ReservationId", "104827")
                .Set("StayDates", "14 Jan 2027 \u2013 17 Jan 2027").Set("GrandTotal", cur + " 345.00")
                .Set("AmountDue", cur + " 120.00").Set("PayBy", "12 Jan 2027 18:00")
                .Set("CheckInDate", "14/01/2027").Set("CheckInTime", "15:10").Set("RoomNo", "204")
                .Set("RoomType", "Deluxe Double").Set("GuestEmail", "amelia.hart@mail.example")
                .Set("GuestPhone", "+44 7700 900123").Set("ArrivalDate", "14/01/2027").Set("DepartureDate", "17/01/2027")
                .Set("BookingSource", "BNBUK website").Set("PaidAmount", cur + " 345.00");
            data.Rooms.Add(new EmailTemplateRoomLine { Name = "Deluxe Double", Plan = "Bed & breakfast", Rooms = "204" });
        }
        data.PayUrl = "https://checkout.example/pay/sample";
        data.ReviewUrl = "https://review.example/sample";
        return data;
    }
}

/// <summary>
/// Reads a message (or the hotel's policies) and rebuilds it from a short list of safe pieces: paragraphs,
/// line breaks, bold, italic, underline, bulleted and numbered lists, and links that start with https://,
/// mailto: or tel:. Everything else is dropped, so whatever a browser sends, only these can reach an email.
/// </summary>
public static class EmailTemplateHtml
{
    private static readonly Regex TokenPattern = new(@"\{\{\s*([A-Za-z0-9_]+)\s*\}\}", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>Tags whose whole content is dropped, not only the tag.</summary>
    private static readonly HashSet<string> DropWithContent = new(StringComparer.OrdinalIgnoreCase)
    {
        "script", "style", "iframe", "object", "embed", "template", "svg", "math", "form", "head", "title",
        "picture", "video", "audio", "table", "button", "textarea", "select", "noscript", "canvas", "map"
    };

    private static readonly HashSet<string> BlockTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "p", "div", "h1", "h2", "h3", "h4", "h5", "h6", "blockquote", "pre", "center", "section", "article",
        "header", "footer", "aside", "main", "nav", "figure", "figcaption", "address", "hr", "dl", "dt", "dd"
    };

    /// <summary>The longest message this module reads. Longer input is cut before it is parsed.</summary>
    public const int MaxInputLength = 60000;

    /// <summary>HTML-encodes the five characters that matter, the same way the page script does.</summary>
    public static string Esc(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        StringBuilder? sb = null;
        for (var i = 0; i < value.Length; i++)
        {
            var rep = value[i] switch { '&' => "&amp;", '<' => "&lt;", '>' => "&gt;", '"' => "&quot;", '\'' => "&#39;", _ => null };
            if (rep is null) { sb?.Append(value[i]); continue; }
            sb ??= new StringBuilder(value.Length + 16).Append(value, 0, i);
            sb.Append(rep);
        }
        return sb?.ToString() ?? value;
    }

    /// <summary>True for a full https address without a user name in it.</summary>
    public static bool IsHttpsUrl(string? value)
    {
        var text = (value ?? string.Empty).Trim();
        if (text.Length == 0 || text.Length > 900 || text.Any(char.IsControl) || text.Any(char.IsWhiteSpace)) return false;
        return Uri.TryCreate(text, UriKind.Absolute, out var uri)
            && uri.Scheme == Uri.UriSchemeHttps && uri.Host.Length > 0 && uri.UserInfo.Length == 0;
    }

    /// <summary>The address a link may open, or empty when it is not one of the three kinds allowed.</summary>
    public static string SafeHref(string? value)
    {
        var text = (value ?? string.Empty).Trim();
        if (text.Length == 0 || text.Length > 900) return string.Empty;
        if (Regex.IsMatch(text, @"^mailto:[^\s@<>""']+@[^\s@<>""']+\.[^\s@<>""']+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return text;
        if (Regex.IsMatch(text, @"^tel:\+?[0-9][0-9 ()\-]{3,24}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return text;
        return IsHttpsUrl(text) ? text : string.Empty;
    }

    /// <summary>One email address, nothing else.</summary>
    public static bool IsEmail(string? value)
    {
        var text = (value ?? string.Empty).Trim();
        if (text.Length is 0 or > 120) return false;
        if (!Regex.IsMatch(text, @"^[^\s@,;<>""']+@[^\s@,;<>""']+\.[^\s@,;<>""']+$", RegexOptions.CultureInvariant)) return false;
        try { return new MailAddress(text).Address == text; }
        catch (FormatException) { return false; }
    }

    // ------------------------------------------------------------------ reading

    /// <summary>Reads markup into blocks (p, ul, ol). Never throws: what it cannot use, it leaves out.</summary>
    public static List<EmailTemplateNode> Parse(string? html)
    {
        var source = html ?? string.Empty;
        if (source.Length > MaxInputLength) source = source[..MaxInputLength];

        var blocks = new List<EmailTemplateNode>();
        var paragraph = new List<EmailTemplateNode>();      // pieces of the paragraph being read
        var open = new List<EmailTemplateNode>();           // b / i / u / a that are open, outermost first
        EmailTemplateNode? list = null;                     // the ul / ol being read
        EmailTemplateNode? item = null;                     // the li being read
        var listDepth = 0;

        List<EmailTemplateNode> Target() => open.Count > 0 ? open[^1].Children : item is not null ? item.Children : paragraph;

        void AddText(string text)
        {
            if (text.Length == 0) return;
            text = text.Replace('\u00a0', ' ');
            var target = Target();
            if (target.Count > 0 && target[^1].Kind == "text") target[^1].Text += text;
            else target.Add(new EmailTemplateNode { Kind = "text", Text = text });
        }

        void FlushParagraph()
        {
            open.Clear();
            if (HasText(paragraph))
            {
                var p = new EmailTemplateNode { Kind = "p" };
                p.Children.AddRange(Tidy(paragraph));
                if (p.Children.Count > 0) blocks.Add(p);
            }
            paragraph = new List<EmailTemplateNode>();
        }

        void FlushItem()
        {
            open.Clear();
            if (item is not null && list is not null && HasText(item.Children))
            {
                var li = new EmailTemplateNode { Kind = "li" };
                li.Children.AddRange(Tidy(item.Children));
                if (li.Children.Count > 0) list.Children.Add(li);
            }
            item = null;
        }

        void FlushList()
        {
            FlushItem();
            if (list is not null && list.Children.Count > 0) blocks.Add(list);
            list = null;
            listDepth = 0;
        }

        var i = 0;
        while (i < source.Length)
        {
            var lt = source.IndexOf('<', i);
            if (lt < 0) { AddText(WebUtility.HtmlDecode(source[i..])); break; }
            if (lt > i) AddText(WebUtility.HtmlDecode(source[i..lt]));

            // a comment, a doctype or a processing instruction: skipped whole
            if (source.AsSpan(lt).StartsWith("<!--", StringComparison.Ordinal))
            {
                var end = source.IndexOf("-->", lt + 4, StringComparison.Ordinal);
                i = end < 0 ? source.Length : end + 3;
                continue;
            }
            if (lt + 1 < source.Length && (source[lt + 1] == '!' || source[lt + 1] == '?'))
            {
                var end = source.IndexOf('>', lt + 1);
                i = end < 0 ? source.Length : end + 1;
                continue;
            }

            var closing = lt + 1 < source.Length && source[lt + 1] == '/';
            var nameStart = lt + (closing ? 2 : 1);
            var nameEnd = nameStart;
            while (nameEnd < source.Length && (char.IsAsciiLetterOrDigit(source[nameEnd]) || source[nameEnd] == ':' || source[nameEnd] == '-')) nameEnd++;
            if (nameEnd == nameStart || !char.IsAsciiLetter(source[nameStart]))
            {
                AddText("<");                // a "<" that starts no tag is just a character
                i = lt + 1;
                continue;
            }

            var name = source[nameStart..nameEnd].ToLowerInvariant();
            var tagEnd = FindTagEnd(source, nameEnd);
            var attributes = closing ? string.Empty : source[nameEnd..Math.Min(tagEnd, source.Length)];
            i = tagEnd >= source.Length ? source.Length : tagEnd + 1;

            if (!closing && DropWithContent.Contains(name))
            {
                var close = source.IndexOf("</" + name, i, StringComparison.OrdinalIgnoreCase);
                if (close < 0) { i = source.Length; break; }
                var closeEnd = source.IndexOf('>', close);
                i = closeEnd < 0 ? source.Length : closeEnd + 1;
                continue;
            }

            switch (name)
            {
                case "br":
                    if (!closing) Target().Add(new EmailTemplateNode { Kind = "br" });
                    break;

                case "b": case "strong": case "i": case "em": case "u": case "a":
                {
                    var kind = name is "strong" ? "b" : name is "em" ? "i" : name;
                    if (closing)
                    {
                        // close the innermost open piece of this kind, and whatever was opened inside it
                        for (var k = open.Count - 1; k >= 0; k--)
                        {
                            if (open[k].Kind != kind && !(kind == "a" && open[k].Kind == "span")) continue;
                            open.RemoveRange(k, open.Count - k);
                            break;
                        }
                        break;
                    }
                    if (open.Count >= 12) break;          // deeper nesting than any message needs
                    var node = new EmailTemplateNode { Kind = kind };
                    if (kind == "a")
                    {
                        node.Href = SafeHref(ReadAttribute(attributes, "href"));
                        if (node.Href.Length == 0) node.Kind = "span";      // not a link we allow: its words stay, the link goes
                    }
                    Target().Add(node);
                    open.Add(node);
                    break;
                }

                case "ul": case "ol":
                    if (closing)
                    {
                        if (list is null) break;
                        if (listDepth > 1) { listDepth--; FlushItem(); }
                        else FlushList();
                        break;
                    }
                    if (list is null)
                    {
                        FlushParagraph();
                        list = new EmailTemplateNode { Kind = name };
                        listDepth = 1;
                    }
                    else
                    {
                        FlushItem();                      // a list inside a list: its points join the outer list
                        listDepth++;
                    }
                    break;

                case "li":
                    if (list is null) { FlushParagraph(); break; }       // a stray point reads as a paragraph
                    FlushItem();
                    if (!closing) item = new EmailTemplateNode { Kind = "li" };
                    break;

                default:
                    if (BlockTags.Contains(name) && list is null) FlushParagraph();
                    break;                                 // any other tag: the tag goes, its words stay
            }
        }

        if (list is not null) FlushList();
        FlushParagraph();
        return blocks;
    }

    /// <summary>The index of the ">" that ends a tag, quotes respected.</summary>
    private static int FindTagEnd(string source, int from)
    {
        var quote = '\0';
        for (var i = from; i < source.Length; i++)
        {
            var c = source[i];
            if (quote != '\0') { if (c == quote) quote = '\0'; continue; }
            if (c is '"' or '\'') quote = c;
            else if (c == '>') return i;
        }
        return source.Length;
    }

    /// <summary>The decoded value of one attribute of a start tag, or empty.</summary>
    private static string ReadAttribute(string attributes, string wanted)
    {
        var i = 0;
        while (i < attributes.Length)
        {
            while (i < attributes.Length && (char.IsWhiteSpace(attributes[i]) || attributes[i] == '/')) i++;
            var start = i;
            while (i < attributes.Length && !char.IsWhiteSpace(attributes[i]) && attributes[i] != '=' && attributes[i] != '/') i++;
            if (i == start) { i++; continue; }
            var name = attributes[start..i];
            while (i < attributes.Length && char.IsWhiteSpace(attributes[i])) i++;
            var value = string.Empty;
            if (i < attributes.Length && attributes[i] == '=')
            {
                i++;
                while (i < attributes.Length && char.IsWhiteSpace(attributes[i])) i++;
                if (i < attributes.Length && attributes[i] is '"' or '\'')
                {
                    var quote = attributes[i++];
                    var end = attributes.IndexOf(quote, i);
                    if (end < 0) end = attributes.Length;
                    value = attributes[i..end];
                    i = Math.Min(end + 1, attributes.Length);
                }
                else
                {
                    var valueStart = i;
                    while (i < attributes.Length && !char.IsWhiteSpace(attributes[i])) i++;
                    value = attributes[valueStart..i];
                }
            }
            if (name.Equals(wanted, StringComparison.OrdinalIgnoreCase)) return WebUtility.HtmlDecode(value);
        }
        return string.Empty;
    }

    private static bool HasText(IEnumerable<EmailTemplateNode> nodes) =>
        nodes.Any(n => n.Kind == "text" ? !string.IsNullOrWhiteSpace(n.Text) : n.Children.Count > 0 && HasText(n.Children));

    /// <summary>Drops line breaks at both ends and pieces that hold nothing.</summary>
    private static List<EmailTemplateNode> Tidy(List<EmailTemplateNode> nodes)
    {
        var list = new List<EmailTemplateNode>();
        foreach (var n in nodes)
        {
            if (n.Kind is "text" or "br") { list.Add(n); continue; }
            var inner = Prune(n);
            if (inner is not null) list.Add(inner);
        }
        while (list.Count > 0 && list[0].Kind == "br") list.RemoveAt(0);
        while (list.Count > 0 && list[^1].Kind == "br") list.RemoveAt(list.Count - 1);
        return list;
    }

    private static EmailTemplateNode? Prune(EmailTemplateNode node)
    {
        var copy = new EmailTemplateNode { Kind = node.Kind, Href = node.Href };
        foreach (var c in node.Children)
        {
            if (c.Kind is "text" or "br") { copy.Children.Add(c); continue; }
            var inner = Prune(c);
            if (inner is not null) copy.Children.Add(inner);
        }
        return copy.Children.Count == 0 ? null : copy;
    }

    // ------------------------------------------------------------------ writing

    /// <summary>The message as it is stored and shown in the editor.</summary>
    public static string Clean(string? html) => Stored(Parse(html), policies: false);

    /// <summary>The hotel's policies: paragraphs with bold, italic and underline only. A link keeps its words, a list point becomes a paragraph.</summary>
    public static string CleanPolicies(string? html) => Stored(Parse(html), policies: true);

    private static string Stored(List<EmailTemplateNode> blocks, bool policies)
    {
        var sb = new StringBuilder();
        foreach (var b in blocks)
        {
            if (b.Kind == "p") { sb.Append("<p>"); Inline(sb, b.Children, policies, null); sb.Append("</p>"); continue; }
            if (policies)
            {
                foreach (var li in b.Children) { sb.Append("<p>"); Inline(sb, li.Children, true, null); sb.Append("</p>"); }
                continue;
            }
            sb.Append('<').Append(b.Kind).Append('>');
            foreach (var li in b.Children) { sb.Append("<li>"); Inline(sb, li.Children, false, null); sb.Append("</li>"); }
            sb.Append("</").Append(b.Kind).Append('>');
        }
        return sb.ToString();
    }

    private static void Inline(StringBuilder sb, List<EmailTemplateNode> nodes, bool noLinks, Func<string, string>? text)
    {
        foreach (var n in nodes)
        {
            switch (n.Kind)
            {
                case "text": sb.Append(text is null ? Esc(n.Text) : text(n.Text)); break;
                case "br": sb.Append("<br>"); break;
                case "a" when !noLinks:
                    sb.Append("<a href=\"").Append(Esc(n.Href)).Append("\">"); Inline(sb, n.Children, noLinks, text); sb.Append("</a>");
                    break;
                case "b": case "i": case "u":
                    sb.Append('<').Append(n.Kind).Append('>'); Inline(sb, n.Children, noLinks, text); sb.Append("</").Append(n.Kind).Append('>');
                    break;
                default: Inline(sb, n.Children, noLinks, text); break;       // a link we do not write: its words only
            }
        }
    }

    /// <summary>
    /// The message as it goes into an email: every piece carries its own style, and text is passed through
    /// <paramref name="text"/> (which fills the {{fields}} and encodes). Links carry an address only when
    /// <paramref name="liveLinks"/> is true: the preview on the page has none to click by mistake.
    /// </summary>
    public static string ForMail(List<EmailTemplateNode> blocks, Func<string, string> text, string linkColor, bool liveLinks, bool policies, int gap)
    {
        var sb = new StringBuilder();
        void Pieces(List<EmailTemplateNode> nodes)
        {
            foreach (var n in nodes)
            {
                switch (n.Kind)
                {
                    case "text": sb.Append(text(n.Text)); break;
                    case "br": sb.Append("<br>"); break;
                    case "a" when !policies:
                        sb.Append("<a ");
                        if (liveLinks) sb.Append("href=\"").Append(Esc(n.Href)).Append("\" ");
                        sb.Append("style=\"color:").Append(linkColor).Append(";text-decoration:underline\">");
                        Pieces(n.Children);
                        sb.Append("</a>");
                        break;
                    case "b": case "i": case "u":
                        sb.Append('<').Append(n.Kind).Append('>'); Pieces(n.Children); sb.Append("</").Append(n.Kind).Append('>');
                        break;
                    default: Pieces(n.Children); break;
                }
            }
        }

        // a list point of the policies is written as a paragraph, so count the paragraphs that will be written
        var total = blocks.Sum(b => b.Kind == "p" || !policies ? 1 : b.Children.Count);
        var written = 0;
        string Margin() => "margin:0 0 " + (++written == total ? "0" : gap + "px");

        foreach (var b in blocks)
        {
            if (b.Kind == "p") { sb.Append("<p style=\"").Append(Margin()).Append("\">"); Pieces(b.Children); sb.Append("</p>"); continue; }
            if (policies)
            {
                foreach (var li in b.Children) { sb.Append("<p style=\"").Append(Margin()).Append("\">"); Pieces(li.Children); sb.Append("</p>"); }
                continue;
            }
            sb.Append('<').Append(b.Kind).Append(" style=\"").Append(Margin()).Append(";padding:0 0 0 22px\">");
            foreach (var li in b.Children) { sb.Append("<li style=\"margin:0 0 4px\">"); Pieces(li.Children); sb.Append("</li>"); }
            sb.Append("</").Append(b.Kind).Append('>');
        }
        return sb.ToString();
    }

    /// <summary>Every run of text of a message, for the checks before saving.</summary>
    public static List<string> Texts(List<EmailTemplateNode> blocks)
    {
        var list = new List<string>();
        void Walk(List<EmailTemplateNode> nodes)
        {
            foreach (var n in nodes) { if (n.Kind == "text") list.Add(n.Text); else Walk(n.Children); }
        }
        foreach (var b in blocks)
        {
            if (b.Kind == "p") Walk(b.Children);
            else foreach (var li in b.Children) Walk(li.Children);
        }
        return list;
    }

    /// <summary>Plain text of a message as paragraphs: the ORA wording is kept this way in the catalogue.</summary>
    public static string FromPlainText(string text)
    {
        var sb = new StringBuilder();
        foreach (var part in Regex.Split((text ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal), @"\n\s*\n"))
        {
            var p = part.Trim();
            if (p.Length == 0) continue;
            sb.Append("<p>").Append(Esc(p).Replace("\n", "<br>", StringComparison.Ordinal)).Append("</p>");
        }
        return Clean(sb.ToString());
    }

    // ------------------------------------------------------------------ {{fields}}

    /// <summary>The {{names}} in a text that are not fields of the email.</summary>
    public static List<string> UnknownFields(string text, ICollection<string> allowed)
    {
        var bad = new List<string>();
        foreach (Match m in TokenPattern.Matches(text ?? string.Empty))
            if (!allowed.Contains(m.Groups[1].Value) && !bad.Contains(m.Value)) bad.Add(m.Value);
        return bad;
    }

    /// <summary>True when a text has a "{" or "}" that belongs to no {{field}}.</summary>
    public static bool HasLooseBrackets(string text)
    {
        var rest = TokenPattern.Replace(text ?? string.Empty, string.Empty);
        return rest.Contains('{') || rest.Contains('}');
    }

    /// <summary>
    /// Text for the HTML of an email: encoded, with each {{field}} of this email replaced by its (encoded) value.
    /// raw = leave the fields in place; markUnknown = show a name that is not a field in red (preview only).
    /// </summary>
    public static string FillHtml(string text, ICollection<string> allowed, IReadOnlyDictionary<string, string> values, bool raw, bool markUnknown)
    {
        return TokenPattern.Replace(Esc(text), m =>
        {
            var name = m.Groups[1].Value;
            if (!allowed.Contains(name))
                return markUnknown ? "<span style=\"padding:0 3px;border-radius:3px;background:#fdecea;color:#b42318\">" + m.Value + "</span>" : m.Value;
            if (raw) return "{{" + name + "}}";
            return values.TryGetValue(name, out var v) ? Esc(v) : string.Empty;
        });
    }

    /// <summary>Text for a subject line: each {{field}} replaced by its value, on one line, no HTML.</summary>
    public static string FillPlain(string text, ICollection<string> allowed, IReadOnlyDictionary<string, string> values)
    {
        var filled = TokenPattern.Replace(text ?? string.Empty, m =>
        {
            var name = m.Groups[1].Value;
            if (!allowed.Contains(name)) return m.Value;
            return values.TryGetValue(name, out var v) ? v : string.Empty;
        });
        var sb = new StringBuilder(filled.Length);
        foreach (var c in filled) sb.Append(char.IsControl(c) ? ' ' : c);        // no line breaks in a mail header
        var line = Regex.Replace(sb.ToString(), @"\s{2,}", " ").Trim();
        return line.Length > 250 ? line[..250] : line;
    }
}

/// <summary>
/// Builds the HTML of an email from the hotel's template, header and policies. The page preview, "Send test"
/// and the real emails all come from here, so what the hotel sees is what the guest gets.
/// Layout is tables with inline styles only: that is what mail programs can show.
/// </summary>
public static class EmailTemplateRenderer
{
    /// <summary>Folder (under wwwroot) of the header drawings that ship with this module.</summary>
    public const string ArtFolder = "img/email-templates";

    public static readonly string[] Styles = { "skyline", "band", "classic", "banner", "none" };
    public static readonly string[] LogoModes = { "name", "property", "upload" };

    private static string Esc(string? value) => EmailTemplateHtml.Esc(value);

    /// <summary>White or near-black, whichever reads on the colour.</summary>
    public static string TextOn(string hex)
    {
        double Channel(int start)
        {
            var n = int.Parse(hex.AsSpan(start, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255d;
            return n <= .04045 ? n / 12.92 : Math.Pow((n + .055) / 1.055, 2.4);
        }
        var light = Channel(1) * .2126 + Channel(3) * .7152 + Channel(5) * .0722;
        return light > .18 ? "#152230" : "#ffffff";
    }

    public static bool IsColor(string? value) =>
        value is { Length: 7 } && value[0] == '#' && value.Skip(1).All(Uri.IsHexDigit);

    /// <summary>The hotel's values plus the booking's, by field name.</summary>
    public static Dictionary<string, string> Values(EmailTemplateHotel hotel, EmailTemplateMailData data)
    {
        var values = new Dictionary<string, string>(data.Fields, StringComparer.Ordinal)
        {
            ["HotelName"] = hotel.Name, ["HotelCity"] = hotel.City, ["HotelAddress"] = hotel.Address,
            ["HotelPhone"] = hotel.Phone, ["HotelEmail"] = hotel.Email
        };
        return values;
    }

    /// <summary>A stored app-relative path (or a full address) as the address a mail program can load.</summary>
    public static string AssetUrl(string assetBase, string? path)
    {
        var value = (path ?? string.Empty).Trim();
        if (value.Length == 0) return string.Empty;
        if (value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || value.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            return value;
        value = value.Replace('\\', '/');
        // A path that climbs ("..") or names a scheme or a drive (":") is never turned into an address.
        if (value.Contains("..", StringComparison.Ordinal) || value.Contains(':')) return string.Empty;
        while (value.StartsWith("~/", StringComparison.Ordinal) || value.StartsWith("./", StringComparison.Ordinal) || value.StartsWith('/'))
            value = value[(value.IndexOf('/') + 1)..];
        if (value.Length == 0) return string.Empty;
        var encoded = string.Join("/", value.Split('/').Select(Uri.EscapeDataString));
        return (assetBase ?? string.Empty).TrimEnd('/') + "/" + encoded;
    }

    public static string Subject(EmailTemplateDefinition email, EmailTemplateContent t, EmailTemplateHotel hotel, EmailTemplateMailData data) =>
        EmailTemplateHtml.FillPlain(t.Subject, EmailTemplateCatalog.FieldNames(email), Values(hotel, data));

    // ------------------------------------------------------------------ the header: five styles

    private static string LogoImage(EmailTemplateBrand b, EmailTemplateRenderOptions o, bool centered)
    {
        if (b.Logo == "name" || string.IsNullOrWhiteSpace(b.LogoPath)) return string.Empty;
        var src = AssetUrl(o.AssetBase, b.LogoPath);
        if (src.Length == 0) return string.Empty;

        // Fits 170 x 54. Outlook ignores max-width, so the width is also given as an attribute when it is known.
        var width = 0;
        if (b.LogoWidth > 0 && b.LogoHeight > 0)
        {
            var scale = Math.Min(1d, Math.Min(170d / b.LogoWidth, 54d / b.LogoHeight));
            width = Math.Max(1, (int)Math.Round(b.LogoWidth * scale));
        }
        return "<img alt=\"" + Esc(b.Name) + "\"" + (o.Mark ? " data-et-img=\"logo\"" : string.Empty) + " src=\"" + Esc(src) + "\"" +
            (width > 0 ? " width=\"" + width.ToString(CultureInfo.InvariantCulture) + "\"" : string.Empty) +
            " style=\"display:block;max-width:170px;max-height:54px;height:auto;" + (centered ? "margin:0 auto;" : string.Empty) + "border:0\">";
    }

    /// <summary>The rows at the top of the email. Empty for "No header".</summary>
    public static string HeadRows(EmailTemplateDefinition email, EmailTemplateContent t, EmailTemplateBrand b, EmailTemplateHotel hotel,
        EmailTemplateMailData data, EmailTemplateRenderOptions o)
    {
        var c = IsColor(b.Color) ? b.Color : "#174847";
        var a = IsColor(b.Accent) ? b.Accent : "#cdb07b";
        var on = TextOn(c);
        var dark = on == "#ffffff";
        var mark = o.Mark ? " data-head=\"1\" title=\"Change the header\"" : string.Empty;
        var compact = o.Compact;

        if (b.Style == "none") return string.Empty;

        if (b.Style == "banner" && !string.IsNullOrWhiteSpace(b.BannerPath))
        {
            var src = AssetUrl(o.AssetBase, b.BannerPath);
            if (src.Length > 0)
                return "<tr><td" + mark + " style=\"padding:0;font-size:0;line-height:0\"><img alt=\"" + Esc(b.Name) + "\"" +
                    (o.Mark ? " data-et-img=\"banner\"" : string.Empty) + " src=\"" + Esc(src) + "\" width=\"620\" style=\"display:block;width:100%;max-width:620px;height:auto;border:0\"></td></tr>";
        }

        var name = o.Raw && b.Name == hotel.Name ? "{{HotelName}}" : Esc(b.Name);

        if (b.Style == "classic")
        {
            var logo = LogoImage(b, o, centered: false);
            var heading = EmailTemplateHtml.FillHtml(t.Title, EmailTemplateCatalog.FieldNames(email), Values(hotel, data), o.Raw, o.Mark);
            return "<tr><td" + mark + " style=\"height:5px;background:" + a + ";font-size:0;line-height:5px\">&nbsp;</td></tr>" +
                "<tr><td" + mark + (compact ? string.Empty : " class=\"et-pad\"") + " bgcolor=\"" + c + "\" style=\"background-color:" + c + ";padding:" + (compact ? "22px 21px 26px" : "28px 35px 32px") + "\">" +
                "<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" style=\"border-collapse:collapse\"><tr><td style=\"vertical-align:middle\">" +
                (logo.Length > 0 ? logo : "<div style=\"font:800 20px/26px Arial,Helvetica,sans-serif;letter-spacing:-.4px;color:" + on + "\">" + name + "</div>") +
                "</td><td align=\"right\" style=\"vertical-align:middle;font:700 10px Arial,Helvetica,sans-serif;letter-spacing:1.2px;white-space:nowrap;color:" + (dark ? "#9DB8C8" : on) + "\">ORA PMS</td></tr></table>" +
                "<div style=\"height:1px;margin:20px 0 24px;font-size:0;line-height:1px;background:" + (dark ? "#2E465B" : "#c9d2da") + "\">&nbsp;</div>" +
                "<div" + (compact ? string.Empty : " class=\"et-h1\"") + " style=\"font:800 " + (compact ? "25" : "29") + "px/1.3 Arial,Helvetica,sans-serif;letter-spacing:-.7px;color:" + on + "\">" + heading + "</div></td></tr>";
        }

        var centeredLogo = LogoImage(b, o, centered: true);
        var block = centeredLogo.Length > 0
            ? centeredLogo
            : "<div" + (compact ? string.Empty : " class=\"et-name\"") + " style=\"font:normal " + (compact ? "19" : "22") + "px/1.3 Georgia,'Times New Roman',serif;letter-spacing:2.5px;text-transform:uppercase;color:" + on + "\">" + name + "</div>" +
              (string.IsNullOrWhiteSpace(b.Second) ? string.Empty
                : "<div style=\"margin-top:7px;font:10px/1.4 Arial,sans-serif;letter-spacing:4px;text-transform:uppercase;color:" + (dark ? "#ecd9af" : on) + "\">" + Esc(b.Second) + "</div>");

        if (b.Style == "skyline" && !compact)
        {
            var shade = dark ? "light" : "dark";
            string Art(string side) =>
                "<td class=\"et-art\" width=\"27%\" valign=\"bottom\" style=\"padding:0;font-size:0;line-height:0\"><img alt=\"\" src=\"" +
                Esc(AssetUrl(o.AssetBase, ArtFolder + "/skyline-" + side + "-" + shade + ".png")) +
                "\" width=\"167\" style=\"display:block;width:100%;max-width:167px;height:auto;border:0\"></td>";
            return "<tr><td" + mark + " bgcolor=\"" + c + "\" style=\"background-color:" + c + ";padding:0;border-bottom:3px solid " + a + "\">" +
                "<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" style=\"border-collapse:collapse\"><tr>" + Art("left") +
                "<td align=\"center\" valign=\"middle\" style=\"padding:26px 4px\">" + block + "</td>" + Art("right") + "</tr></table></td></tr>";
        }

        return "<tr><td" + mark + " align=\"center\" bgcolor=\"" + c + "\" style=\"background-color:" + c + ";padding:" + (compact ? "20px 12px 21px" : "27px 12px 28px") + ";border-bottom:3px solid " + a + "\">" + block + "</td></tr>";
    }

    // ------------------------------------------------------------------ the box ORA PMS fills in from the booking

    private static string Button(string text, string url, string background, string color, string border, bool live)
    {
        return "<table role=\"presentation\" cellpadding=\"0\" cellspacing=\"0\" style=\"margin:18px 0 0;border-collapse:separate\"><tr>" +
            "<td bgcolor=\"" + background + "\" style=\"padding:11px 19px;border:1px solid " + border + ";border-radius:5px;background:" + background + "\">" +
            "<a " + (live && url.Length > 0 ? "href=\"" + Esc(url) + "\" " : string.Empty) +
            "style=\"display:inline-block;color:" + color + ";font:bold 14px Arial,sans-serif;text-decoration:none\">" + Esc(text) + "</a></td></tr></table>";
    }

    private static string Block(EmailTemplateDefinition email, EmailTemplateMailData data, Dictionary<string, string> values,
        EmailTemplateRenderOptions o, string key, string c, string on)
    {
        var compact = o.Compact;
        var kind = email.BlockKind;

        string V(string name) => o.Raw && email.Fields.Any(f => f.Key == name) ? "{{" + name + "}}" : Esc(values.TryGetValue(name, out var v) ? v : string.Empty);
        string Cell(string label, string value, bool full = false) =>
            "<td " + (full ? "colspan=\"2\"" : "width=\"50%\"") + " style=\"padding:10px 13px;vertical-align:top\"><div style=\"font:11px/1.6 Arial,sans-serif;color:#667682\">" + label +
            "</div><div style=\"font:600 " + (compact ? "12.5" : "14") + "px/1.6 Arial,sans-serif;color:#223843\">" + value + "</div></td>";
        string Row(string first, string second = "") => "<tr>" + first + second + "</tr>";
        string Head(string text) => "<tr><td colspan=\"2\" style=\"padding:11px 13px;border-bottom:1px solid #dde6e7;font:bold 13px/1.45 Arial,sans-serif;color:" + key + "\">" + text + "</td></tr>";
        string Wrap(string rows) =>
            "<table role=\"presentation\" width=\"100%\" cellspacing=\"0\" cellpadding=\"0\" style=\"margin:19px 0 0;border:1px solid #e0e7e9;border-radius:7px;border-spacing:0;border-collapse:separate;background:#f6f8f9;table-layout:fixed\">" + rows + "</table>";

        string Rooms(bool withNumbers, string placeholder)
        {
            const string line = "padding:9px 13px;border-top:1px solid #dde6e7;font:13px/1.5 Arial,sans-serif;color:#334451";
            if (o.Raw) return "<tr><td colspan=\"2\" style=\"" + line + "\">{{" + placeholder + "}}</td></tr>";
            var sb = new StringBuilder();
            foreach (var room in data.Rooms)
            {
                var parts = new List<string>();
                if (!string.IsNullOrWhiteSpace(room.Quantity)) parts.Add(Esc(room.Quantity.Trim()) + " &times;");
                if (!string.IsNullOrWhiteSpace(room.Plan)) parts.Add(Esc(room.Plan.Trim()));
                // "Room 204", "Room 112, 305"; words such as "To be assigned" are shown as they are
                if (withNumbers && !string.IsNullOrWhiteSpace(room.Rooms))
                    parts.Add((room.Rooms.Any(char.IsDigit) ? "Room " : string.Empty) + Esc(room.Rooms.Trim()));
                if (!string.IsNullOrWhiteSpace(room.Dates)) parts.Add(Esc(room.Dates.Trim()));
                if (!string.IsNullOrWhiteSpace(room.Amount)) parts.Add(Esc(room.Amount.Trim()));
                sb.Append("<tr><td colspan=\"2\" style=\"").Append(line).Append("\"><b style=\"color:#223843\">")
                  .Append(Esc(string.IsNullOrWhiteSpace(room.Name) ? "Room" : room.Name.Trim())).Append("</b>");
                foreach (var part in parts) sb.Append(" &nbsp;&middot;&nbsp; ").Append(part);
                sb.Append("</td></tr>");
            }
            return sb.ToString();
        }

        var reference = Head("Booking reference&nbsp; &middot; &nbsp;" + V("ReservationId") + (data.Provisional && !o.Raw ? "&nbsp; &middot; &nbsp;Provisional" : string.Empty));
        string Money(string name) => o.Raw ? "{{" + name + "}}" : Esc(values.TryGetValue(name, out var v) ? v : string.Empty);

        switch (kind)
        {
            case "booking":
                return Wrap(reference + Row(Cell("Stay dates", V("StayDates")), Cell("Total amount", V("GrandTotal"))) + Rooms(false, "GuestRoomRows"));

            case "hotel":
                return Wrap(reference + Row(Cell("Stay dates", V("StayDates")), Cell("Total amount", V("GrandTotal"))) +
                    Row(Cell("Guest", V("GuestName")), Cell("Guest contact", V("GuestPhone") + "<br>" + V("GuestEmail"))) + Rooms(true, "HotelRoomRows"));

            case "payment":
            {
                var url = o.Raw ? "{{PaymentUrl}}" : data.PayUrl;
                return Wrap(reference + Row(Cell("Amount to pay", V("AmountDue")), Cell("Pay by", V("PayBy")))) +
                    Button("Pay securely", url, c, on, c, o.LiveLinks) +
                    "<div style=\"margin-top:12px;font:12px/1.6 Arial,sans-serif;color:#667682\">For your security, pay through this link only. Do not email your card details.</div>" +
                    "<div style=\"margin-top:8px;font:12px/1.6 Arial,sans-serif;color:#667682;word-break:break-all\">If the button does not work, copy this address into your browser:<br>" +
                    (o.Raw ? "{{PaymentUrl}}" : Esc(data.PayUrl)) + "</div>";
            }

            case "welcome":
                return Wrap(Row(Cell("Check-in date", V("CheckInDate")), Cell("Check-in time", V("CheckInTime"))) +
                    Row(Cell("Room number", V("RoomNo")), Cell("Room type", V("RoomType"))));

            case "checkout":
                if (!o.Raw && string.IsNullOrWhiteSpace(data.ReviewUrl)) return string.Empty;     // this booking has no review link
                return Wrap(Row(Cell("We would love your feedback", "Tell us about your stay", true))) +
                    Button("Leave a review", o.Raw ? "{{ReviewUrl}}" : data.ReviewUrl, c, on, c, o.LiveLinks);

            case "bnb":
                return Wrap(reference + Row(Cell("Arrival", V("ArrivalDate")), Cell("Departure", V("DepartureDate"))) + Rooms(true, "RoomRows") +
                    Row(Cell("Paid amount", Money("PaidAmount"), true)));

            case "bnbhotel":
                return Wrap(reference + Row(Cell("Booking source", V("BookingSource")), Cell("Guest", V("GuestName"))) +
                    Row(Cell("Guest contact", V("GuestPhone") + "<br>" + V("GuestEmail"), true)) +
                    Row(Cell("Arrival", V("ArrivalDate")), Cell("Departure", V("DepartureDate"))) + Rooms(true, "RoomRows") +
                    Row(Cell("Paid amount", Money("PaidAmount"), true)));

            default:
                return string.Empty;
        }
    }

    // ------------------------------------------------------------------ the hotel's policies

    /// <summary>The policies paragraph(s) under a thin line. Empty when the hotel has written none.</summary>
    public static string PoliciesBlock(string? policiesHtml, EmailTemplateRenderOptions o)
    {
        var blocks = EmailTemplateHtml.Parse(policiesHtml);
        if (blocks.Count == 0) return string.Empty;
        var inner = o.Raw ? "{{HotelPolicies}}" : EmailTemplateHtml.ForMail(blocks, EmailTemplateHtml.Esc, "#5a6b78", false, policies: true, gap: 9);
        return "<div" + (o.Mark ? " data-pol=\"1\" title=\"Change the hotel policies\"" : string.Empty) +
            " style=\"margin:22px 0 0;padding:15px 0 0;border-top:1px solid #e6ebed;font:" + (o.Compact ? "12" : "12.5") + "px/1.6 Arial,sans-serif;color:#5a6b78\">" + inner + "</div>";
    }

    /// <summary>The hotel's address lines for the foot of an email. Lines that are empty are left out.</summary>
    private static string ContactLines(Dictionary<string, string> values, EmailTemplateRenderOptions o)
    {
        if (o.Raw) return "{{HotelAddress}}<br>{{HotelPhone}} &nbsp;&middot;&nbsp; {{HotelEmail}}<br>";
        string Get(string name) => values.TryGetValue(name, out var v) ? v.Trim() : string.Empty;
        var second = new[] { Get("HotelPhone"), Get("HotelEmail") }.Where(x => x.Length > 0).Select(Esc).ToArray();
        var sb = new StringBuilder();
        if (Get("HotelAddress").Length > 0) sb.Append(Esc(Get("HotelAddress"))).Append("<br>");
        if (second.Length > 0) sb.Append(string.Join(" &nbsp;&middot;&nbsp; ", second)).Append("<br>");
        return sb.ToString();
    }

    // ------------------------------------------------------------------ the whole email

    /// <summary>The email itself: one table, as wide as its container. Document() puts the page around it.</summary>
    public static string Mail(EmailTemplateDefinition email, EmailTemplateContent t, EmailTemplateBrand b, string? policiesHtml,
        EmailTemplateHotel hotel, EmailTemplateMailData data, EmailTemplateRenderOptions o)
    {
        var c = IsColor(b.Color) ? b.Color : "#174847";
        var on = TextOn(c);
        var dark = on == "#ffffff";
        var key = dark ? c : "#25394c";
        var compact = o.Compact;
        var pad = compact ? "21px" : "35px";
        var classic = b.Style == "classic";
        var values = Values(hotel, data);
        var allowed = EmailTemplateCatalog.FieldNames(email);
        var showBlock = !email.BlockOptional || t.Details;
        var systemButton = email.BlockKind is "payment" or "checkout";
        var url = (t.Url ?? string.Empty).Trim();
        var cta = (t.Cta ?? string.Empty).Trim();
        var cls = compact ? string.Empty : " class=\"et-pad\"";

        string Fill(string text) => EmailTemplateHtml.FillHtml(text, allowed, values, o.Raw, o.Mark);

        var sb = new StringBuilder(8192);
        sb.Append("<table role=\"presentation\" cellpadding=\"0\" cellspacing=\"0\" width=\"100%\" style=\"border-collapse:collapse;background:#ffffff;color:#293d48;table-layout:fixed;font-family:Arial,sans-serif\">");
        sb.Append(HeadRows(email, t, b, hotel, data, o));
        sb.Append("<tr><td").Append(cls).Append(" style=\"padding:").Append(compact ? "21px" : "26px").Append(' ').Append(pad)
          .Append(" 22px;font:").Append(compact ? "14" : "15").Append("px/1.55 Arial,sans-serif;color:#334451\">");
        if (!classic)
            sb.Append("<div").Append(compact ? string.Empty : " class=\"et-h1\"").Append(" style=\"margin-bottom:17px;font:normal ").Append(compact ? "25" : "30")
              .Append("px/1.22 Georgia,'Times New Roman',serif;color:").Append(key).Append("\">").Append(Fill(t.Title)).Append("</div>");
        sb.Append("<div>").Append(EmailTemplateHtml.ForMail(EmailTemplateHtml.Parse(t.Body), Fill, key, o.LiveLinks, policies: false, gap: 13)).Append("</div>");
        if (showBlock) sb.Append(Block(email, data, values, o, key, c, on));
        if (cta.Length > 0 && EmailTemplateHtml.IsHttpsUrl(url))
            sb.Append(systemButton ? Button(cta, url, "#ffffff", key, c, o.LiveLinks) : Button(cta, url, c, on, c, o.LiveLinks));
        if (t.Policies) sb.Append(PoliciesBlock(policiesHtml, o));
        sb.Append("</td></tr><tr><td").Append(cls).Append(" style=\"padding:16px ").Append(pad).Append(";border-top:1px solid #e6ebed;")
          .Append(classic ? "background:#F6F9FB;" : string.Empty).Append("font:12px/1.7 Arial,sans-serif;color:#657584;text-align:").Append(classic ? "left" : "center").Append("\">");
        if (t.Contact) sb.Append(ContactLines(values, o));
        sb.Append("<span style=\"font-size:11px;color:#687a89\">&copy; ").Append(o.Raw ? "{{Year}}" : DateTime.UtcNow.Year.ToString(CultureInfo.InvariantCulture)).Append(' ')
          .Append(o.Raw ? "{{HotelName}}" : Esc(hotel.Name)).Append(" &nbsp;&middot;&nbsp; Powered by ORA PMS</span></td></tr></table>");
        return sb.ToString();
    }

    /// <summary>The header alone, for the small preview in the header dialog.</summary>
    public static string HeadOnly(EmailTemplateDefinition email, EmailTemplateContent t, EmailTemplateBrand b, EmailTemplateHotel hotel,
        EmailTemplateMailData data, EmailTemplateRenderOptions o)
    {
        var rows = HeadRows(email, t, b, hotel, data, o);
        return rows.Length == 0 ? string.Empty
            : "<table role=\"presentation\" cellpadding=\"0\" cellspacing=\"0\" width=\"100%\" style=\"border-collapse:collapse;table-layout:fixed\">" + rows + "</table>";
    }

    /// <summary>The end of an email (policies, then the hotel's address), for the preview in the policies dialog.</summary>
    public static string PoliciesOnly(string? policiesHtml, EmailTemplateHotel hotel, EmailTemplateRenderOptions o)
    {
        var block = PoliciesBlock(policiesHtml, o);
        var values = Values(hotel, new EmailTemplateMailData());
        return "<div style=\"padding:0 26px 18px\">" +
            (block.Length > 0 ? block : "<div style=\"padding:16px 0 0;font:12.5px/1.6 Arial,sans-serif;color:#7b8a96\">No policies: the email ends with the hotel address.</div>") + "</div>" +
            "<div style=\"padding:14px 26px;border-top:1px solid #e6ebed;font:12px/1.7 Arial,sans-serif;color:#657584;text-align:center\">" + ContactLines(values, o) +
            "<span style=\"font-size:11px;color:#687a89\">&copy; " + DateTime.UtcNow.Year.ToString(CultureInfo.InvariantCulture) + " " + Esc(hotel.Name) + " &nbsp;&middot;&nbsp; Powered by ORA PMS</span></div>";
    }

    /// <summary>
    /// The complete message as it is handed to the mail server: the email in a 620px column on a pale page,
    /// with the few rules a phone needs (mail programs that ignore them simply show the same email, narrower).
    /// </summary>
    public static string Document(string subject, string preheader, string mail)
    {
        return "<!doctype html>\n<html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">" +
            "<meta name=\"x-apple-disable-message-reformatting\"><title>" + Esc(subject) + "</title>\n<style>\n" +
            "@media screen and (max-width:480px){.et-outer{padding:0!important}.et-pad{padding-left:21px!important;padding-right:21px!important}" +
            ".et-h1{font-size:25px!important}.et-name{font-size:19px!important}.et-art{display:none!important;width:0!important;max-height:0!important;overflow:hidden!important}}\n" +
            "</style></head>\n<body style=\"margin:0;padding:0;background:#eff3f6;-webkit-text-size-adjust:100%\">\n" +
            (string.IsNullOrWhiteSpace(preheader) ? string.Empty
                : "<div style=\"display:none!important;font-size:1px;color:#eff3f6;line-height:1px;opacity:0;max-height:0;max-width:0;overflow:hidden;mso-hide:all\">" + Esc(preheader) + "</div>\n") +
            "<table role=\"presentation\" border=\"0\" cellpadding=\"0\" cellspacing=\"0\" width=\"100%\" style=\"border-collapse:collapse;background:#eff3f6\"><tr><td class=\"et-outer\" align=\"center\" style=\"padding:26px 10px 40px\">\n" +
            "<table role=\"presentation\" border=\"0\" cellpadding=\"0\" cellspacing=\"0\" width=\"620\" style=\"width:100%;max-width:620px;border-collapse:collapse;background:#ffffff;text-align:left\"><tr><td style=\"padding:0\">\n" +
            mail + "\n</td></tr></table>\n</td></tr></table>\n</body></html>";
    }
}

/// <summary>
/// The one door the sending services use. They already build their own (built-in) email; just before they
/// send it they ask here whether the hotel has its own template:
///   null          = no (or anything went wrong here): send the built-in email exactly as before;
///   Send = false  = the hotel switched this email off: do not send it;
///   otherwise     = send this subject and this HTML, and a copy to each address in Copies.
/// Nothing in here can stop an email: every failure is logged and answered with null.
/// </summary>
public static class EmailTemplateMail
{
    public static async Task<EmailTemplateMailPlan?> TryComposeAsync(string? connectionString, ILogger? logger, string? hotelId,
        EmailTemplateMailData? data, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(connectionString) || string.IsNullOrWhiteSpace(hotelId) || data is null) return null;
        logger ??= NullLogger.Instance;
        try
        {
            return await new EmailTemplateService(connectionString, logger).ComposeAsync(hotelId, data, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // An email must never fail because of its template: the caller falls back to the built-in one.
            logger.LogWarning(ex, "Email Templates: the {EmailKey} email of hotel {HotelId} could not be built from its template; the built-in email is sent instead.", data.Key, hotelId);
            return null;
        }
    }

    /// <summary>The same for code that is not async (the BNBUK booking endpoint).</summary>
    public static EmailTemplateMailPlan? TryCompose(string? connectionString, ILogger? logger, string? hotelId, EmailTemplateMailData? data)
    {
        try
        {
            return Task.Run(() => TryComposeAsync(connectionString, logger, hotelId, data)).GetAwaiter().GetResult();
        }
        catch (Exception)
        {
            return null;
        }
    }
}
