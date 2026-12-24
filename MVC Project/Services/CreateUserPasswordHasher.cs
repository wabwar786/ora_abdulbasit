#nullable enable

using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Orapmshms.Services;

/// <summary>
/// CreateUser - password storage.
///
/// A STATIC helper class, so the master's convention-based service registration ignores
/// it (anything in Services/ with a constructor the container cannot supply fails
/// registration; interfaces, their implementations and static helpers are fine).
///
/// The legacy page stored Convert.ToBase64String(UTF8(password)). That is encoding, not
/// hashing - one line decodes it. This class can produce and verify a real PBKDF2 hash,
/// and Verify() accepts BOTH formats, so an install can move over without a migration:
/// existing base64 rows keep working, and every row this page writes afterwards is
/// hashed.
///
/// It ships with CreateUserOptions.UsePasswordHashing = false, because the Login page is
/// not part of this module and still compares against base64. Switching the flag on
/// WITHOUT pointing Login at Verify() would lock out every newly created user.
/// HANDOVER point 1.
/// </summary>
public static class CreateUserPasswordHasher
{
    private const string Marker = "PBKDF2$";
    private const int SaltBytes = 16;
    private const int HashBytes = 32;
    private const int Iterations = 210000;

    /// <summary>The value to store, in whichever format the switch selects.</summary>
    public static string Create(string password, bool useHashing)
    {
        if (password == null) { throw new ArgumentNullException(nameof(password)); }

        if (!useHashing)
        {
            return Convert.ToBase64String(Encoding.UTF8.GetBytes(password));
        }

        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var hash = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password), salt, Iterations, HashAlgorithmName.SHA256, HashBytes);

        return Marker
             + Iterations.ToString(CultureInfo.InvariantCulture) + "$"
             + Convert.ToBase64String(salt) + "$"
             + Convert.ToBase64String(hash);
    }

    /// <summary>
    /// True when the typed password matches what is stored, in either format.
    /// Point the Login page at this one method and both formats work side by side.
    /// </summary>
    public static bool Verify(string password, string? stored)
    {
        if (password == null || string.IsNullOrEmpty(stored)) { return false; }

        if (!stored.StartsWith(Marker, StringComparison.Ordinal))
        {
            // the legacy format - compared in fixed time anyway
            var legacy = Convert.ToBase64String(Encoding.UTF8.GetBytes(password));
            return CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(legacy), Encoding.UTF8.GetBytes(stored));
        }

        var parts = stored.Substring(Marker.Length).Split('$');
        if (parts.Length != 3) { return false; }

        int iterations;
        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out iterations)
            || iterations <= 0)
        {
            return false;
        }

        byte[] salt, expected;
        try
        {
            salt = Convert.FromBase64String(parts[1]);
            expected = Convert.FromBase64String(parts[2]);
        }
        catch (FormatException)
        {
            return false;
        }

        var actual = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, expected.Length);

        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    /// <summary>True when a stored value is still in the old reversible format.</summary>
    public static bool IsLegacyFormat(string? stored)
    {
        return !string.IsNullOrEmpty(stored) && !stored.StartsWith(Marker, StringComparison.Ordinal);
    }
}
