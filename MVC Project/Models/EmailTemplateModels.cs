namespace Orapmshms.Models;

/// <summary>Build stamp of the Email Templates module. Shown on the page and set as data-build on its root.</summary>
public static class EmailTemplateInfo
{
    public const string Build = "20261230e2";
    public const string Version = "1.1";
    public const string BuildDate = "30 Dec 2026";

    /// <summary>
    /// False in this build: the services that send the emails (reservation, check-in / check-out, payment link,
    /// BNBUK) do NOT ask for the hotel's template yet, so real emails are still the built-in ORA ones. The page
    /// keeps templates, previews them and sends tests, and says plainly that real emails are not changed.
    /// It becomes true only in a build where those services call EmailTemplateMail (it is set by the build,
    /// never by a setting): then the page's wording changes to "the next email goes out like this".
    /// </summary>
    public static bool SendingConnected { get; internal set; }
}

/// <summary>What the /EmailTemplates view renders. The hotel is always the signed-in session's.</summary>
public sealed class EmailTemplatePageViewModel
{
    public string HotelName { get; set; } = string.Empty;
    public bool CanEdit { get; set; }
    public bool LoadFailed { get; set; }
    public EmailTemplatePageData Data { get; set; } = new();
}

/// <summary>Everything the page script needs, sent once as a JSON island and again after "Data".</summary>
public sealed class EmailTemplatePageData
{
    public EmailTemplateHotel Hotel { get; set; } = new();

    /// <summary>False until the hotel starts using Email Templates: until then its guests get the built-in ORA emails.</summary>
    public bool Active { get; set; }

    /// <summary>False while real emails do not use these templates yet (see EmailTemplateInfo.SendingConnected).</summary>
    public bool Connected { get; set; }

    /// <summary>The address "Send test" starts with.</summary>
    public string TestTo { get; set; } = string.Empty;

    /// <summary>The sender of the hotel's emails as "Name &lt;address&gt;", empty when the hotel has no sender set up.</summary>
    public string From { get; set; } = string.Empty;

    public List<EmailTemplateDefinition> Emails { get; set; } = new();

    /// <summary>The hotel's saved templates by email key. An email that is not in here uses the ORA default.</summary>
    public Dictionary<string, EmailTemplateContent> Saved { get; set; } = new();

    /// <summary>The ORA default of each email, by key.</summary>
    public Dictionary<string, EmailTemplateContent> Defaults { get; set; } = new();

    public EmailTemplateBrand Brand { get; set; } = new();
    public EmailTemplateBrand BrandDefault { get; set; } = new();
    public string Policies { get; set; } = string.Empty;
    public int PolicyMax { get; set; }
    public List<EmailTemplateSample> Samples { get; set; } = new();
    public EmailTemplatePropertyLogo PropertyLogo { get; set; } = new();

    /// <summary>False when the SQL script of this module has not been run yet.</summary>
    public bool TablesExist { get; set; } = true;

    /// <summary>
    /// False while no public address of this site is known (it is only ever opened as localhost or by a
    /// machine name): mail programs cannot load pictures from such an address, so emails go out with the
    /// plain header until the page is used once from the site's real address.
    /// </summary>
    public bool PicturesReachable { get; set; } = true;
}

public sealed class EmailTemplateHotel
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = "Hotel";
    public string City { get; set; } = string.Empty;
    public string Address { get; set; } = string.Empty;
    public string Phone { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string Currency { get; set; } = "GBP";

    /// <summary>HotelsSignUpTB.logo exactly as stored. Never sent to the browser.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string LogoStored { get; set; } = string.Empty;
}

/// <summary>One of the emails ORA PMS sends by itself.</summary>
public sealed class EmailTemplateDefinition
{
    public string Key { get; set; } = string.Empty;
    public string Group { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Icon { get; set; } = string.Empty;
    public string When { get; set; } = string.Empty;
    public string To { get; set; } = string.Empty;

    /// <summary>True for the emails that go to the hotel's own address.</summary>
    public bool Hotel { get; set; }

    /// <summary>True for an email staff send with a button: it has no off switch.</summary>
    public bool Fixed { get; set; }

    public List<EmailTemplateField> Fields { get; set; } = new();
    public string BlockName { get; set; } = string.Empty;
    public bool BlockOptional { get; set; }
    public string BlockAuto { get; set; } = string.Empty;

    // ---- used on the server only

    /// <summary>booking | hotel | payment | welcome | checkout | bnb | bnbhotel</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string BlockKind { get; set; } = string.Empty;

    [System.Text.Json.Serialization.JsonIgnore]
    public string DefaultSubject { get; set; } = string.Empty;

    /// <summary>The subject of the same email for a provisional reservation, where it differs.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string ProvisionalSubject { get; set; } = string.Empty;

    [System.Text.Json.Serialization.JsonIgnore]
    public string DefaultTitle { get; set; } = string.Empty;

    /// <summary>The ORA wording as plain text: a blank line starts a new paragraph.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string DefaultBody { get; set; } = string.Empty;
}

public sealed class EmailTemplateField
{
    public string Key { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
}

/// <summary>
/// One piece of a message after it has been read: a block (p, ul, ol), a list point (li) or a piece of
/// a line (text, br, b, i, u, a). A message is rebuilt from these, so nothing else can get into an email.
/// </summary>
public sealed class EmailTemplateNode
{
    public string Kind { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
    public string Href { get; set; } = string.Empty;
    public List<EmailTemplateNode> Children { get; } = new();
}

public sealed class EmailTemplateSample
{
    public string Name { get; set; } = string.Empty;
    public string About { get; set; } = string.Empty;

    /// <summary>The sample's value of each field, shown beside the field in "Insert field".</summary>
    public Dictionary<string, string> Values { get; set; } = new();
}

public sealed class EmailTemplatePropertyLogo
{
    public bool Found { get; set; }
    public string Url { get; set; } = string.Empty;

    /// <summary>Set when the logo is a kind of file that some mail programs cannot show (WEBP, SVG).</summary>
    public string Warning { get; set; } = string.Empty;
}

/// <summary>The words and the sending settings of one email. Same shape in the browser, the request and the table.</summary>
public sealed class EmailTemplateContent
{
    public string Subject { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;

    /// <summary>The message: paragraphs, line breaks, bold, italic, underline, lists and links only.</summary>
    public string Body { get; set; } = string.Empty;

    public bool Details { get; set; } = true;
    public bool Contact { get; set; } = true;
    public bool Policies { get; set; } = true;
    public string Cta { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public bool On { get; set; } = true;
    public bool Copy { get; set; }
    public string Extra { get; set; } = string.Empty;
}

/// <summary>Header and colours: one set for every email of the hotel.</summary>
public sealed class EmailTemplateBrand
{
    /// <summary>skyline | band | classic | banner | none</summary>
    public string Style { get; set; } = "skyline";

    public string Name { get; set; } = string.Empty;
    public string Second { get; set; } = string.Empty;

    /// <summary>name | property | upload</summary>
    public string Logo { get; set; } = "name";

    /// <summary>App-relative path of the logo in use (uploaded, or the property logo as it was found).</summary>
    public string LogoPath { get; set; } = string.Empty;

    /// <summary>Size of that logo in pixels (0 = not known). Outlook needs a width to keep a large logo small.</summary>
    public int LogoWidth { get; set; }

    public int LogoHeight { get; set; }

    public string BannerPath { get; set; } = string.Empty;
    public string Color { get; set; } = "#174847";
    public string Accent { get; set; } = "#cdb07b";
}

/// <summary>How an email is being built this time.</summary>
public sealed class EmailTemplateRenderOptions
{
    /// <summary>Phone size (the preview's phone button). A real email uses its own narrow-screen rules instead.</summary>
    public bool Compact { get; set; }

    /// <summary>Leave the {{fields}} in place (Download HTML).</summary>
    public bool Raw { get; set; }

    /// <summary>Preview on the page: marks the header and the policies, and shows a name that is not a field in red.</summary>
    public bool Mark { get; set; }

    /// <summary>Links and buttons carry their address. False in the preview on the page.</summary>
    public bool LiveLinks { get; set; }

    /// <summary>What pictures are loaded from: "" or "/app" on the page, "https://host/app" in an email.</summary>
    public string AssetBase { get; set; } = string.Empty;
}

/// <summary>Who is asking and from where. Built by the controller from the signed-in session and the request.</summary>
public sealed class EmailTemplateContext
{
    public string HotelId { get; set; } = string.Empty;
    public string User { get; set; } = string.Empty;

    /// <summary>This site's public address, e.g. https://pms.example.com (no trailing slash). Emails load pictures from it.</summary>
    public string SiteUrl { get; set; } = string.Empty;

    /// <summary>The application's path base ("" or "/app"), for pictures shown on the page itself.</summary>
    public string PathBase { get; set; } = string.Empty;

    /// <summary>
    /// Finds the hotel's property logo (HotelsSignUpTB.logo as stored) under wwwroot. Set by the controller,
    /// which knows where wwwroot is; the service calls it once it has read the hotel.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Func<string?, EmailTemplateLogoFile>? FindPropertyLogo { get; set; }

    /// <summary>The property logo as it was found (app-relative path), or empty. Filled in by the service.</summary>
    public string PropertyLogoPath { get; set; } = string.Empty;

    public int PropertyLogoWidth { get; set; }
    public int PropertyLogoHeight { get; set; }
    public string PropertyLogoWarning { get; set; } = string.Empty;
}

/// <summary>A picture found or stored under wwwroot.</summary>
public sealed class EmailTemplateLogoFile
{
    /// <summary>App-relative path (or a full address), empty when nothing was found.</summary>
    public string Path { get; set; } = string.Empty;

    public int Width { get; set; }
    public int Height { get; set; }

    /// <summary>Why the picture cannot be used, or a warning about it.</summary>
    public string Message { get; set; } = string.Empty;
}

/// <summary>What the tables hold for one hotel. Brand is null until the hotel saves something here.</summary>
public sealed class EmailTemplateState
{
    /// <summary>False when the two Email Templates tables are not in the database yet.</summary>
    public bool TablesExist { get; set; } = true;

    public EmailTemplateHotel Hotel { get; set; } = new();

    /// <summary>The sender of the hotel's emails (EmailSettingsTB), for the From line of the preview.</summary>
    public string SenderEmail { get; set; } = string.Empty;

    public string SenderName { get; set; } = string.Empty;
    public EmailTemplateBrand? Brand { get; set; }
    public string Policies { get; set; } = string.Empty;

    /// <summary>The address of this site as it was when the hotel last saved, e.g. https://pms.example.com. Pictures in emails load from it.</summary>
    public string SiteUrl { get; set; } = string.Empty;

    public Dictionary<string, EmailTemplateContent> Templates { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class EmailTemplateSaveRequest
{
    public string Key { get; set; } = string.Empty;
    public EmailTemplateContent Content { get; set; } = new();
}

public sealed class EmailTemplateKeyRequest
{
    public string Key { get; set; } = string.Empty;
}

public sealed class EmailTemplatePoliciesRequest
{
    public string Html { get; set; } = string.Empty;
}

public sealed class EmailTemplatePreviewRequest
{
    public string Key { get; set; } = string.Empty;
    public EmailTemplateContent Content { get; set; } = new();
    public int Sample { get; set; }
    public bool Compact { get; set; }

    /// <summary>mail (the whole email) | head (the header alone) | policies (the end of the email)</summary>
    public string Part { get; set; } = "mail";

    /// <summary>The header being edited in the dialog, not saved yet.</summary>
    public EmailTemplateBrand? Brand { get; set; }

    /// <summary>The policies being edited in the dialog, not saved yet.</summary>
    public string? Policies { get; set; }

    /// <summary>True marks the header and the policies so the page can open their dialogs on a click.</summary>
    public bool Mark { get; set; }

    /// <summary>True leaves the {{fields}} in place (Download HTML).</summary>
    public bool Raw { get; set; }

    /// <summary>A logo picked in the header dialog and not saved yet: the page shows its own copy in the preview.</summary>
    public bool PendingLogo { get; set; }

    public int PendingLogoWidth { get; set; }
    public int PendingLogoHeight { get; set; }
    public bool PendingBanner { get; set; }
}

public sealed class EmailTemplateTestRequest
{
    public string Key { get; set; } = string.Empty;
    public EmailTemplateContent Content { get; set; } = new();
    public int Sample { get; set; }
    public string To { get; set; } = string.Empty;
}

public sealed class EmailTemplatePreviewResult
{
    public bool Ok { get; set; } = true;
    public string Message { get; set; } = string.Empty;
    public string Subject { get; set; } = string.Empty;
    public string Html { get; set; } = string.Empty;
    public string From { get; set; } = string.Empty;
    public string To { get; set; } = string.Empty;
    public string Copy { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
}

/// <summary>Answer to every save on the page. Errors are keyed by the box they belong to.</summary>
public sealed class EmailTemplateResult
{
    public bool Ok { get; set; }
    public string Message { get; set; } = string.Empty;
    public Dictionary<string, string> Errors { get; set; } = new();

    /// <summary>The template as it was saved (cleaned). Null when the email is back on the ORA default.</summary>
    public EmailTemplateContent? Saved { get; set; }

    public EmailTemplateBrand? Brand { get; set; }
    public string? Policies { get; set; }
    public bool Active { get; set; }

    /// <summary>Uploaded pictures this save replaced. The controller removes them from disk.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public List<string> ReplacedPaths { get; } = new();

    public static EmailTemplateResult Fail(string message) => new() { Ok = false, Message = message };

    public static EmailTemplateResult Invalid(Dictionary<string, string> errors) =>
        new() { Ok = false, Message = "Check the box marked in red.", Errors = errors };
}

/// <summary>An uploaded logo or banner after the controller has checked and stored it.</summary>
public sealed class EmailTemplateBrandRequest
{
    public EmailTemplateBrand Brand { get; set; } = new();

    /// <summary>App-relative path of a logo uploaded with this save, or empty.</summary>
    public string NewLogoPath { get; set; } = string.Empty;

    public int NewLogoWidth { get; set; }
    public int NewLogoHeight { get; set; }
    public string NewBannerPath { get; set; } = string.Empty;
}

/// <summary>One room line of a booking, for the details box of an email.</summary>
public sealed class EmailTemplateRoomLine
{
    public string Name { get; set; } = string.Empty;
    public string Plan { get; set; } = string.Empty;

    /// <summary>Assigned room numbers. Only the emails to the hotel show them.</summary>
    public string Rooms { get; set; } = string.Empty;

    public string Dates { get; set; } = string.Empty;
    public string Quantity { get; set; } = string.Empty;
    public string Amount { get; set; } = string.Empty;
}

/// <summary>
/// What one of the sending services knows about the email it is about to send. The values are plain text:
/// they are HTML-encoded when the email is built.
/// </summary>
public sealed class EmailTemplateMailData
{
    /// <summary>booking | provisional | payment | welcome | checkout | hotel | bnbguest | bnbhotel</summary>
    public string Key { get; set; } = string.Empty;

    public Dictionary<string, string> Fields { get; } = new(StringComparer.Ordinal);
    public List<EmailTemplateRoomLine> Rooms { get; } = new();

    /// <summary>A provisional reservation (shown in the details box of the email to the hotel).</summary>
    public bool Provisional { get; set; }

    /// <summary>The secure checkout address of a payment link email.</summary>
    public string PayUrl { get; set; } = string.Empty;

    /// <summary>The review address of a thank-you email, or empty when the booking has none.</summary>
    public string ReviewUrl { get; set; } = string.Empty;

    public EmailTemplateMailData Set(string field, string? value)
    {
        Fields[field] = (value ?? string.Empty).Trim();
        return this;
    }
}

/// <summary>What to send. Null from the composer means "send the built-in email exactly as before".</summary>
public sealed class EmailTemplateMailPlan
{
    /// <summary>False when the hotel has switched this email off.</summary>
    public bool Send { get; set; } = true;

    public string Subject { get; set; } = string.Empty;
    public string Html { get; set; } = string.Empty;

    /// <summary>More addresses that get this email (the hotel's own, or the extra address of a hotel email).</summary>
    public List<string> Copies { get; set; } = new();
}

/// <summary>The hotel's SMTP settings (EmailSettingsTB), used by "Send test".</summary>
public sealed class EmailTemplateSmtp
{
    public string FromEmail { get; set; } = string.Empty;
    public string FromName { get; set; } = string.Empty;
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; }
    public bool Ssl { get; set; }
    public string User { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
}

/// <summary>A message handed to the mail server by "Send test".</summary>
public sealed class EmailTemplateOutgoing
{
    public string To { get; set; } = string.Empty;
    public string Subject { get; set; } = string.Empty;
    public string Html { get; set; } = string.Empty;
}
