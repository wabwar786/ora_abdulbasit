using Orapmshms.Models;

namespace Orapmshms.Services;

/// <summary>
/// Email Templates: each hotel's own wording, header and policies for the emails ORA PMS sends by itself.
/// The hotel always comes from the signed-in session (EmailTemplateContext), never from the request.
/// </summary>
public interface IEmailTemplateService
{
    /// <summary>Everything the page shows: the emails, the hotel's saved templates, its header and its policies.</summary>
    Task<EmailTemplatePageData> GetPageAsync(EmailTemplateContext context, CancellationToken cancellationToken = default);

    /// <summary>The hotel starts using Email Templates as they stand. From then on its emails are built here.</summary>
    Task<EmailTemplateResult> ActivateAsync(EmailTemplateContext context, CancellationToken cancellationToken = default);

    /// <summary>Saves the words and Sending settings of one email. Errors come back keyed by the box they belong to.</summary>
    Task<EmailTemplateResult> SaveTemplateAsync(EmailTemplateContext context, EmailTemplateSaveRequest request, CancellationToken cancellationToken = default);

    /// <summary>Puts the words of one email back on the ORA default. Its Sending settings stay.</summary>
    Task<EmailTemplateResult> RestoreTemplateAsync(EmailTemplateContext context, string? key, CancellationToken cancellationToken = default);

    /// <summary>Saves the header and colours: one set for every email of the hotel.</summary>
    Task<EmailTemplateResult> SaveBrandAsync(EmailTemplateContext context, EmailTemplateBrandRequest request, CancellationToken cancellationToken = default);

    /// <summary>Saves the hotel's policies text: one for every email of the hotel.</summary>
    Task<EmailTemplateResult> SavePoliciesAsync(EmailTemplateContext context, string? html, CancellationToken cancellationToken = default);

    /// <summary>The email as it would be sent, built from what is in the editor right now (nothing is saved).</summary>
    Task<EmailTemplatePreviewResult> PreviewAsync(EmailTemplateContext context, EmailTemplatePreviewRequest request, CancellationToken cancellationToken = default);

    /// <summary>Sends that email to one address, with a sample booking.</summary>
    Task<EmailTemplateResult> SendTestAsync(EmailTemplateContext context, EmailTemplateTestRequest request, CancellationToken cancellationToken = default);

    /// <summary>For the sending services: what to send for this email of this hotel (see EmailTemplateMail).</summary>
    Task<EmailTemplateMailPlan?> ComposeAsync(string hotelId, EmailTemplateMailData data, CancellationToken cancellationToken = default);
}
