using System.Globalization;
using System.Text.RegularExpressions;

namespace DeployAI.Core.Providers;

/// <summary>
/// The CPU and memory ceiling every container on DeployAt's shared servers runs under (plan item
/// 6.3, owner decision D-T). Values are in Docker's own notation, which Coolify writes straight into
/// the container's <c>cpus</c> and <c>mem_limit</c>: <c>"1"</c> or <c>"0.5"</c> CPUs, <c>"1g"</c> or
/// <c>"512m"</c> of memory. Coolify's default for both is <c>"0"</c>, which means unlimited, so on a
/// shared box one tenant's runaway build or leak could starve every other tenant on it.
/// </summary>
/// <param name="Cpus">Coolify's <c>limits_cpus</c>.</param>
/// <param name="Memory">Coolify's <c>limits_memory</c>.</param>
public sealed partial record ContainerLimits(string Cpus, string Memory)
{
    /// <summary>D-T: 1 CPU.</summary>
    public const string DefaultCpus = "1";

    /// <summary>D-T: 1 GB.</summary>
    public const string DefaultMemory = "1g";

    /// <summary>A CPU count Docker accepts: a positive number, fractions allowed.</summary>
    public static bool IsValidCpus(string? value) =>
        !string.IsNullOrWhiteSpace(value) && CpusPattern().IsMatch(value.Trim());

    /// <summary>A memory size Docker accepts: a whole number with an optional b, k, m or g unit.</summary>
    public static bool IsValidMemory(string? value) =>
        !string.IsNullOrWhiteSpace(value) && MemoryPattern().IsMatch(value.Trim());

    /// <summary>"1 CPU and 1 GB of memory" — the limits in the words the deploy log uses.</summary>
    public string Describe() => $"{DescribeCpus(Cpus)} and {DescribeMemory(Memory)} of memory";

    private static string DescribeCpus(string cpus)
    {
        var trimmed = cpus.Trim();
        return decimal.TryParse(trimmed, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value) && value == 1m
            ? "1 CPU"
            : $"{trimmed} CPUs";
    }

    private static string DescribeMemory(string memory)
    {
        var trimmed = memory.Trim();
        var match = MemoryPattern().Match(trimmed);
        if (!match.Success)
        {
            return trimmed;
        }

        var unit = match.Groups["unit"].Value.ToLowerInvariant() switch
        {
            "g" => "GB",
            "m" => "MB",
            "k" => "KB",
            _ => "bytes"
        };
        return $"{match.Groups["amount"].Value} {unit}";
    }

    [GeneratedRegex(@"^(?:\d+(?:\.\d+)?|\.\d+)$", RegexOptions.CultureInvariant)]
    private static partial Regex CpusPattern();

    [GeneratedRegex(@"^(?<amount>\d+)(?<unit>[bkmgBKMG]?)$", RegexOptions.CultureInvariant)]
    private static partial Regex MemoryPattern();
}
