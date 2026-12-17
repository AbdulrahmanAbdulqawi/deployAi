using System.Globalization;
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
/// <para>
/// Only <see cref="Evidence.Path"/> and <see cref="Evidence.Fact"/> are hashed.
/// <see cref="Evidence.Detector"/> and <see cref="Evidence.Tier"/> are left out on purpose: they
/// describe DeployAI, not the user's repository, so renaming a detector or re-tiering a rule must not
/// tell every user with an override that their repository changed. Order and duplicates do not matter.
/// </para>
/// <para>
/// Each piece of evidence is encoded as <c>{path.Length}:{path}{fact.Length}:{fact}\n</c>, lengths in
/// UTF-16 code units, written in invariant digits. The length prefix is what makes the encoding
/// injective: reading a decimal length up to the first <c>:</c> and then exactly that many characters
/// recovers each field whatever characters it contains, so two different evidence sets cannot produce
/// the same text. The first version joined path and fact with a raw newline, under which
/// <c>("a\nb", "c")</c> and <c>("a", "b\nc")</c> both hashed <c>a\nb\nc\n</c>, and so did a set of two
/// facts and a single fact whose text spelled both (1.1 review finding).
/// </para>
/// <para>
/// Changing the encoding changes every fingerprint, and a stored override whose fingerprint differs is
/// reported as "your repository changed since you chose this". That change was free when it was made:
/// no override rows existed yet, because nothing wrote <c>ProjectSpecOverride</c> then, so it invalidated
/// nothing. <c>PUT /api/projects/{id}/spec-overrides</c> (plan item 1.24) now stores them, so a further
/// change to this encoding needs a migration of the stored fingerprints, which is why a test pins its
/// output.
/// </para>
/// </remarks>
public static class EvidenceFingerprint
{
    /// <summary>
    /// Lowercase hex SHA-256 over the distinct, ordinal-sorted, length-prefixed
    /// <c>{path.Length}:{path}{fact.Length}:{fact}\n</c> lines, UTF-8 encoded.
    /// </summary>
    public static string Compute(IEnumerable<Evidence> evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        var lines = evidence
            .Select(e => Encode(e.Path) + Encode(e.Fact))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(line => line, StringComparer.Ordinal);

        var builder = new StringBuilder();
        foreach (var line in lines)
            builder.Append(line).Append('\n');

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()))).ToLowerInvariant();
    }

    private static string Encode(string? value)
    {
        value ??= string.Empty;
        return value.Length.ToString(CultureInfo.InvariantCulture) + ":" + value;
    }
}
