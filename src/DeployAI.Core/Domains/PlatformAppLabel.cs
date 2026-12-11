using System.Security.Cryptography;
using System.Text;
using DeployAI.Core.Deployments;

namespace DeployAI.Core.Domains;

/// <summary>
/// The naming rule for an app's address on DeployAt's own domain, <c>&lt;label&gt;.deployat.com</c>
/// (plan item 6.6, owner decision D-R).
/// </summary>
/// <remarks>
/// <para>
/// The rule: <c>{slug}[-api]-{suffix}</c>, where <c>slug</c> is the project name reduced to a DNS label
/// (<see cref="PlatformSubdomain.Slugify"/>, at most <see cref="MaxSlugLength"/> characters, <c>app</c> when
/// nothing usable is left), <c>-api</c> marks a server so the two halves of one app read apart, and
/// <c>suffix</c> is the start of the lowercase base32 (<c>a-z2-7</c>) SHA-256 of the deploy target's id,
/// <see cref="DefaultSuffixLength"/> characters unless that label is already given, then longer two
/// characters at a time up to <see cref="MaxSuffixLength"/>.
/// </para>
/// <para>
/// Every user shares the zone, so a name from the project name alone would hand the second "shop" the
/// first one's address, let anyone claim a name that reads as someone else's, and could take the
/// operator's own hosts (<c>coolify</c>, <c>www</c>). The suffix is what makes two apps' names differ; the
/// unique index on the stored label is what makes a collision impossible rather than unlikely. The label
/// is stored when first given and never derived again, so renaming the project does not move the app.
/// </para>
/// </remarks>
public static class PlatformAppLabel
{
    public const int DefaultSuffixLength = 6;

    public const int MaxSuffixLength = 16;

    /// <summary>Leaves room for <c>-api-</c> and the longest suffix inside a 63-character label.</summary>
    public const int MaxSlugLength = 40;

    private const string Base32Alphabet = "abcdefghijklmnopqrstuvwxyz234567";

    /// <summary>The label for one deploy target. Pure: the same inputs always give the same label.</summary>
    public static string Build(
        string projectName, Guid deployTargetId, string? role, int suffixLength = DefaultSuffixLength)
    {
        suffixLength = Math.Clamp(suffixLength, DefaultSuffixLength, MaxSuffixLength);

        var slug = PlatformSubdomain.Slugify(projectName);
        if (slug.Length > MaxSlugLength)
        {
            slug = slug[..MaxSlugLength].Trim('-');
        }

        if (slug.Length == 0)
        {
            slug = "app";
        }

        var marker = string.Equals(role, DeploymentPartRoles.Server, StringComparison.OrdinalIgnoreCase) ? "-api" : string.Empty;
        return $"{slug}{marker}-{Suffix(deployTargetId, suffixLength)}";
    }

    /// <summary>
    /// A lowercase letters-digits-hyphen label of at most 63 characters that neither starts nor ends with
    /// a hyphen and is not an IDNA (<c>xx--</c>) label.
    /// </summary>
    public static bool IsValid(string label)
    {
        if (string.IsNullOrEmpty(label) || label.Length > 63 || label[0] == '-' || label[^1] == '-')
        {
            return false;
        }

        if (label.Length >= 4 && label[2] == '-' && label[3] == '-')
        {
            return false;
        }

        return label.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-');
    }

    /// <summary>Whether <paramref name="hostname"/> is <paramref name="domain"/> or a name below it.</summary>
    public static bool IsUnder(string hostname, string domain)
    {
        var zone = domain.Trim().Trim('.');
        var host = hostname.Trim().Trim('.');
        if (zone.Length == 0 || host.Length == 0)
        {
            return false;
        }

        return string.Equals(host, zone, StringComparison.OrdinalIgnoreCase) ||
               host.EndsWith($".{zone}", StringComparison.OrdinalIgnoreCase);
    }

    private static string Suffix(Guid deployTargetId, int length)
    {
        var hash = SHA256.HashData(deployTargetId.ToByteArray());
        var builder = new StringBuilder(length);
        var buffer = 0;
        var bits = 0;
        foreach (var b in hash)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5 && builder.Length < length)
            {
                builder.Append(Base32Alphabet[(buffer >> (bits - 5)) & 31]);
                bits -= 5;
            }

            if (builder.Length == length)
            {
                break;
            }
        }

        return builder.ToString();
    }
}
