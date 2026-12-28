using System.Security.Cryptography;
using System.Text;

namespace Orapmshms.Services;

/// <summary>
/// Password verification for ORAPMS.
///
/// The existing database stores passwords Base64 encoded. Base64 is an encoding,
/// not a security control: anyone with read access to dbo.Hms_accounts can
/// recover every password. This class lets the application verify BOTH formats,
/// so the stored values can be migrated to a real hash without any downtime and
/// without locking a single user out:
///
///   * <see cref="Verify"/> accepts a legacy Base64 value or a PBKDF2 value.
///   * <see cref="NeedsUpgrade"/> reports that a stored value is still legacy.
///   * <see cref="Hash"/> produces the new format.
///
/// The controller/service only rewrites a stored password when
/// Security:UpgradeLegacyPasswords is switched on in configuration, so enabling
/// the migration is a deliberate step taken after the column has been widened
/// (see sql/ORAPMS_Login_Dashboard_Indexes.sql, Part 4).
/// </summary>
public static class PasswordHasher
{
    private const string Prefix = "PBKDF2$";
    private const int SaltBytes = 16;
    private const int KeyBytes = 32;
    private const int Iterations = 120_000;

    /// <summary>
    /// A fixed hash used when the account does not exist, so an unknown user and
    /// a wrong password cost the same amount of time. Computed once at start-up.
    /// </summary>
    public static readonly string DummyHash = Hash(Guid.NewGuid().ToString("N"));

    /// <summary>
    /// Generates a cryptographically secure temporary password.
    ///
    /// Characters that are easy to misread when typed from an email are left
    /// out (0/O, 1/l/I), and one character from each class is guaranteed so the
    /// result always satisfies a mixed-case + digit + symbol policy. The final
    /// shuffle is a Fisher-Yates using RandomNumberGenerator, so no position is
    /// predictable.
    /// </summary>
    public static string GenerateTemporaryPassword(int length = 12)
    {
        const string upper = "ABCDEFGHJKLMNPQRSTUVWXYZ";
        const string lower = "abcdefghijkmnopqrstuvwxyz";
        const string digits = "23456789";
        const string symbols = "!@#$%*?";
        const string all = upper + lower + digits + symbols;

        if (length < 8) length = 8;

        var chars = new char[length];
        chars[0] = Pick(upper);
        chars[1] = Pick(lower);
        chars[2] = Pick(digits);
        chars[3] = Pick(symbols);

        for (var i = 4; i < length; i++)
            chars[i] = Pick(all);

        // Fisher-Yates so the guaranteed characters are not always first.
        for (var i = chars.Length - 1; i > 0; i--)
        {
            var j = RandomNumberGenerator.GetInt32(i + 1);
            (chars[i], chars[j]) = (chars[j], chars[i]);
        }

        return new string(chars);

        static char Pick(string set) => set[RandomNumberGenerator.GetInt32(set.Length)];
    }

    /// <summary>
    /// Produces the value to store in dbo.Hms_accounts.[password].
    ///
    /// It follows the same rule the login path uses: PBKDF2 once
    /// Security:UpgradeLegacyPasswords is on and the column has been widened,
    /// otherwise the legacy Base64 format so the account keeps working with the
    /// current column size. Verification accepts both either way.
    /// </summary>
    public static string EncodeForStorage(string plainPassword, bool useHashing) =>
        useHashing
            ? Hash(plainPassword)
            : Convert.ToBase64String(Encoding.UTF8.GetBytes(plainPassword ?? string.Empty));

    /// <summary>Produces a value in the form PBKDF2$iterations$salt$hash.</summary>
    public static string Hash(string plainPassword)
    {
        plainPassword ??= string.Empty;

        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var key = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(plainPassword),
            salt,
            Iterations,
            HashAlgorithmName.SHA256,
            KeyBytes);

        return string.Concat(
            Prefix,
            Iterations.ToString(),
            "$",
            Convert.ToBase64String(salt),
            "$",
            Convert.ToBase64String(key));
    }

    /// <summary>True when the stored value is still the legacy Base64 format.</summary>
    public static bool NeedsUpgrade(string? storedValue) =>
        !string.IsNullOrEmpty(storedValue) &&
        !storedValue.StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>
    /// Verifies a password against either format. Comparison is always
    /// fixed-time so the result cannot be probed with timing.
    /// </summary>
    public static bool Verify(string plainPassword, string? storedValue)
    {
        plainPassword ??= string.Empty;

        if (string.IsNullOrEmpty(storedValue))
            return false;

        return storedValue.StartsWith(Prefix, StringComparison.Ordinal)
            ? VerifyPbkdf2(plainPassword, storedValue)
            : VerifyLegacyBase64(plainPassword, storedValue);
    }

    private static bool VerifyLegacyBase64(string plainPassword, string storedValue)
    {
        // Exactly the comparison the Web Forms login performed, but done in
        // memory with a fixed-time compare instead of inside the SQL predicate.
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(plainPassword));
        return FixedTimeEquals(encoded, storedValue.Trim());
    }

    private static bool VerifyPbkdf2(string plainPassword, string storedValue)
    {
        try
        {
            var parts = storedValue.Split('$');
            if (parts.Length != 4)
                return false;

            if (!int.TryParse(parts[1], out var iterations) || iterations <= 0)
                return false;

            var salt = Convert.FromBase64String(parts[2]);
            var expected = Convert.FromBase64String(parts[3]);

            var actual = Rfc2898DeriveBytes.Pbkdf2(
                Encoding.UTF8.GetBytes(plainPassword),
                salt,
                iterations,
                HashAlgorithmName.SHA256,
                expected.Length);

            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static bool FixedTimeEquals(string left, string right)
    {
        var a = Encoding.UTF8.GetBytes(left);
        var b = Encoding.UTF8.GetBytes(right);

        // FixedTimeEquals requires equal lengths; pad to the same size so the
        // length itself does not create a timing signal.
        var size = Math.Max(a.Length, b.Length);
        var pa = new byte[size];
        var pb = new byte[size];
        Buffer.BlockCopy(a, 0, pa, 0, a.Length);
        Buffer.BlockCopy(b, 0, pb, 0, b.Length);

        return CryptographicOperations.FixedTimeEquals(pa, pb) && a.Length == b.Length;
    }
}
