using System.Security.Cryptography;

namespace DeployAI.Api.Services;

/// <summary>
/// Values DeployAI invents on the user's behalf, so nobody has to think up a signing key.
/// </summary>
/// <remarks>
/// Shared rather than duplicated: the wizard suggests these when a repository scan finds a secret,
/// and the missing-configuration flow suggests them when an application says at startup that a
/// secret is absent. Two generators drifting apart would mean one path producing values the other
/// path's app rejects.
/// </remarks>
public static class GeneratedSecrets
{
    /// <summary>
    /// Whether <paramref name="name"/> holds a credential another service issues, which no generated
    /// value can stand in for. Those are left empty, so the missing-setting check names them.
    /// </summary>
    /// <remarks>
    /// Read by the name's ending, separators ignored, so <c>Anthropic__ApiKey</c> and
    /// <c>OPENAI_API_KEY</c> are one shape. Publishing DeployAt itself prefilled its Anthropic key and
    /// three OAuth client secrets with random strings (2026-12-17). <c>*_SECRET_KEY</c> is not on the
    /// list: Django's <c>SECRET_KEY</c> is the app's own and must be generated.
    /// </remarks>
    public static bool IsIssuedElsewhere(string name)
    {
        var compact = new string(name.Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
        return IssuedElsewhereEndings.Any(ending => compact.EndsWith(ending, StringComparison.Ordinal));
    }

    private static readonly string[] IssuedElsewhereEndings =
        ["PRIVATEKEY", "APIKEY", "CLIENTSECRET", "ACCESSKEY", "ACCESSKEYID", "AUTHTOKEN"];

    /// <summary>Alphanumeric, long enough for a JWT signing key.</summary>
    public static string Secret(int length = 48)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
        return string.Create(length, alphabet, static (span, chars) =>
        {
            Span<byte> bytes = stackalloc byte[span.Length];
            RandomNumberGenerator.Fill(bytes);
            for (var i = 0; i < span.Length; i++)
            {
                span[i] = chars[bytes[i] % chars.Length];
            }
        });
    }

    /// <summary>
    /// A password satisfying the strictest common policy: upper, lower, digit, and symbol.
    /// Symbols exclude anything docker compose / .env files treat specially ($, #, quotes,
    /// backslash) so the value survives Coolify's env interpolation verbatim. An alphanumeric-only
    /// password crash-looped a live deploy once — ASP.NET Identity rejects it at seed time.
    /// </summary>
    public static string Password(int length = 20)
    {
        const string upper = "ABCDEFGHIJKLMNOPQRSTUVWXYZ";
        const string lower = "abcdefghijklmnopqrstuvwxyz";
        const string digits = "0123456789";
        const string symbols = "!@^*-_+=?.";
        const string all = upper + lower + digits + symbols;

        Span<byte> bytes = stackalloc byte[length + 4];
        RandomNumberGenerator.Fill(bytes);

        var result = new char[length];
        for (var i = 0; i < length; i++)
        {
            result[i] = all[bytes[i] % all.Length];
        }

        // Guarantee one of each class at random-but-distinct positions.
        result[bytes[length] % length] = upper[bytes[length] % upper.Length];
        var positions = new HashSet<int> { bytes[length] % length };
        var classSets = new[] { lower, digits, symbols };
        for (var c = 0; c < classSets.Length; c++)
        {
            var pos = bytes[length + 1 + c] % length;
            while (positions.Contains(pos))
            {
                pos = (pos + 1) % length;
            }

            positions.Add(pos);
            result[pos] = classSets[c][bytes[length + 1 + c] % classSets[c].Length];
        }

        return new string(result);
    }

    /// <summary>
    /// Phoenix's signing key. Plug's cookie session store raises on a <c>secret_key_base</c> shorter
    /// than 64 bytes, so the 48-character default offered for this key would have been accepted,
    /// saved, and then crashed the app it was generated for (plan item 2.20).
    /// </summary>
    internal const string SecretKeyBase = "SECRET_KEY_BASE";

    private const int SecretKeyBaseLength = 64;

    /// <summary>
    /// The value to offer for a key, by what the name implies. Passwords need every character
    /// class; Phoenix's <c>SECRET_KEY_BASE</c> needs 64 characters; everything else is a plain
    /// high-entropy string.
    /// </summary>
    public static string For(string keyName)
    {
        if (keyName.Contains("PASSWORD", StringComparison.OrdinalIgnoreCase))
            return Password();
        return string.Equals(keyName, SecretKeyBase, StringComparison.OrdinalIgnoreCase)
            ? Secret(SecretKeyBaseLength)
            : Secret();
    }
}
