using System.Security.Cryptography;
using System.Text;

namespace DeployAI.Core.Detection;

/// <summary>One fact in the repository that a detector used to reach a value (DD-4).</summary>
/// <param name="Path">The repo-relative file or directory the fact was read from (see <see cref="RepositoryPath"/>).</param>
/// <param name="Fact">What was found there, in words a user can read ("depends on next@14").</param>
/// <param name="Detector">The detector that read it.</param>
/// <param name="Tier">How strong the fact is; see <see cref="EvidenceTiers"/>.</param>
public sealed record Evidence(string Path, string Fact, string Detector, int Tier);

/// <summary>Strength of an <see cref="Evidence"/>, strongest first (doc 14 §2.3).</summary>
public static class EvidenceTiers
{
    /// <summary>The repository says so explicitly (a config file naming the value).</summary>
    public const int ExplicitConfig = 5;

    /// <summary>A dependency in the unit's own manifest.</summary>
    public const int OwnManifest = 4;

    /// <summary>A framework's config file exists, with no dependency backing it.</summary>
    public const int ConfigFileOnly = 3;

    /// <summary>A dependency hoisted from a parent manifest, not declared by the unit itself.</summary>
    public const int HoistedDependency = 1;
}

/// <summary>
/// A stable hash of a set of evidence, stored with a user's override so a later detection can tell
/// whether the repository changed since the user chose (DD-5).
/// </summary>
/// <remarks>
/// Only <see cref="Evidence.Path"/> and <see cref="Evidence.Fact"/> are hashed.
/// <see cref="Evidence.Detector"/> and <see cref="Evidence.Tier"/> are left out on purpose: they
/// describe DeployAI, not the user's repository, so renaming a detector or re-tiering a rule must not
/// tell every user with an override that their repository changed. Order and duplicates do not matter.
/// </remarks>
public static class EvidenceFingerprint
{
    /// <summary>Lowercase hex SHA-256 over the distinct, ordinal-sorted <c>path\nfact</c> lines.</summary>
    public static string Compute(IEnumerable<Evidence> evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        var lines = evidence
            .Select(e => $"{e.Path}\n{e.Fact}")
            .Distinct(StringComparer.Ordinal)
            .OrderBy(line => line, StringComparer.Ordinal);

        var builder = new StringBuilder();
        foreach (var line in lines)
            builder.Append(line).Append('\n');

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()))).ToLowerInvariant();
    }
}
