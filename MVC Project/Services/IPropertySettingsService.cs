#nullable enable

using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Orapmshms.Models;

namespace Orapmshms.Services;

/// <summary>Reads and writes the Property Settings page data.</summary>
public interface IPropertySettingsService
{
    /// <summary>
    /// Loads the dropdowns plus one property and its taxes in a single round trip.
    /// Pass a blank hotelId to get the first hotel in the list.
    /// </summary>
    Task<PropertySettingsViewModel> LoadAsync(
        string? hotelId, PropertySettingsScope scope, CancellationToken ct);

    /// <summary>Saves the property, its linked hotel account and its taxes in one transaction.</summary>
    Task<PropertySettingsSaveResult> SaveAsync(
        PropertySettingsSaveRequest request,
        PropertySettingsScope scope,
        IFormFile? logoFile,
        IFormFile? imageFile,
        CancellationToken ct);

    /// <summary>Turns a stored logo / image value into a url that really resolves.</summary>
    string ResolveExistingImageUrl(string? storedPath);

    /// <summary>Opens an image that sits in the project folder but outside wwwroot.</summary>
    (Stream Content, string ContentType)? OpenProjectImage(string? relativePath);
}
