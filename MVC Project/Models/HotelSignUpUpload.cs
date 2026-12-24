#nullable enable

using System;
using System.IO;
using System.Linq;
using Microsoft.AspNetCore.Http;

namespace Orapmshms.Models;

/// <summary>
/// Decides whether an uploaded file is really an image, and what to call it on
/// disk.
///
/// THIS IS THE BIGGEST HOLE THE OLD PAGE HAD. Its UploadFile() checked the
/// size and nothing else, then did file.SaveAs(Server.MapPath("~/LogoImages/")
/// + name) using the browser's own file name. A file called shell.aspx went
/// straight into a web-served folder under its own name and could then be
/// requested and executed. Three things close it:
///
///   1. the extension must be one of four image extensions,
///   2. the first bytes of the file must match that image format,
///   3. the stored name is generated here - the browser's name is never used.
/// </summary>
public static class HotelSignUpUpload
{
    private static readonly string[] Allowed = { ".png", ".jpg", ".jpeg", ".gif", ".webp" };

    public static string Extension(IFormFile file)
    {
        var raw = Path.GetExtension(file.FileName ?? string.Empty) ?? string.Empty;
        return raw.Trim().ToLowerInvariant();
    }

    public static bool IsAllowedExtension(IFormFile file) => Allowed.Contains(Extension(file));

    /// <summary>
    /// Reads the first bytes and checks them against the format the extension
    /// claims. An .exe renamed to .png fails here.
    /// </summary>
    public static bool LooksLikeAnImage(IFormFile file)
    {
        if (!IsAllowedExtension(file)) return false;

        Span<byte> head = stackalloc byte[12];
        int read;

        try
        {
            using var stream = file.OpenReadStream();
            read = stream.Read(head);
        }
        catch (IOException)
        {
            return false;
        }

        if (read < 12) return false;

        var ext = Extension(file);

        // PNG  89 50 4E 47 0D 0A 1A 0A
        if (ext == ".png")
            return head[0] == 0x89 && head[1] == 0x50 && head[2] == 0x4E && head[3] == 0x47 &&
                   head[4] == 0x0D && head[5] == 0x0A && head[6] == 0x1A && head[7] == 0x0A;

        // JPEG FF D8 FF
        if (ext is ".jpg" or ".jpeg")
            return head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF;

        // GIF  "GIF87a" or "GIF89a"
        if (ext == ".gif")
            return head[0] == 0x47 && head[1] == 0x49 && head[2] == 0x46 && head[3] == 0x38 &&
                   (head[4] == 0x37 || head[4] == 0x39) && head[5] == 0x61;

        // WEBP "RIFF" .... "WEBP"
        if (ext == ".webp")
            return head[0] == 0x52 && head[1] == 0x49 && head[2] == 0x46 && head[3] == 0x46 &&
                   head[8] == 0x57 && head[9] == 0x45 && head[10] == 0x42 && head[11] == 0x50;

        return false;
    }

    /// <summary>
    /// The name the file is stored under. Nothing from the browser survives -
    /// only a new GUID and the extension we already validated.
    /// </summary>
    public static string SafeFileName(IFormFile file) =>
        Guid.NewGuid().ToString("N") + Extension(file);
}
