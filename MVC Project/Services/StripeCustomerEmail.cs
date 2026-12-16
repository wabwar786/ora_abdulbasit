using System;
using System.Linq;
using System.Net;
using System.Net.Mail;
using System.Threading;
using System.Threading.Tasks;
using Stripe;

namespace Orapmshms.Services;

/// <summary>
/// Email is optional on Stripe Customer creation. Keep the real guest email
/// when it is a valid single address; omit placeholders and malformed values.
/// Never invent an address or change the stored reservation email.
/// </summary>
internal static class StripeCustomerEmail
{
    internal static string? Normalize(string? email)
    {
        string value = (email ?? string.Empty).Trim();

        // Includes missing values and placeholders such as Not-Available, N/A,
        // none and null. Reject whitespace/control characters inside an address.
        if (value.Length == 0 || value.Length > 512 ||
            value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            return null;

        if (!MailAddress.TryCreate(value, out var parsed) ||
            !string.Equals(parsed.Address, value, StringComparison.Ordinal) ||
            !parsed.Host.Contains('.') ||
            parsed.Host.StartsWith(".", StringComparison.Ordinal) ||
            parsed.Host.EndsWith(".", StringComparison.Ordinal) ||
            parsed.Host.Contains("..", StringComparison.Ordinal) ||
            Uri.CheckHostName(parsed.Host) != UriHostNameType.Dns)
            return null;

        return value;
    }

    internal static async Task<Customer> CreateAsync(
        CustomerService service,
        CustomerCreateOptions customerOptions,
        RequestOptions requestOptions,
        CancellationToken cancellationToken = default)
    {
        customerOptions.Email = Normalize(customerOptions.Email);

        try
        {
            return await service.CreateAsync(customerOptions, requestOptions, cancellationToken);
        }
        catch (StripeException ex) when (
            customerOptions.Email != null &&
            ex.HttpStatusCode == HttpStatusCode.BadRequest &&
            string.Equals(ex.StripeError?.Type, "invalid_request_error", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(ex.StripeError?.Code, "email_invalid", StringComparison.OrdinalIgnoreCase))
        {
            // Stripe may reject a format accepted by the local email parser.
            // Retry only explicit Customer email validation failures, before
            // attaching/cloning the card or creating a PaymentIntent.
            // Keep the original idempotency key and all other parameters.
            customerOptions.Email = null;
            return await service.CreateAsync(customerOptions, requestOptions, cancellationToken);
        }
    }
}
