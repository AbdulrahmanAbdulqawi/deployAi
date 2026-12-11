using DeployAI.Core.Providers;
using Microsoft.Extensions.Options;

namespace DeployAI.Infrastructure.Options;

/// <summary>
/// DeployAt's own Coolify — the servers a user deploys onto when they have connected nothing of
/// their own (plan item 6.1, owner decisions D-Q and D-S). Read from environment variables
/// (<c>Platform__CoolifyUrl</c>, <c>Platform__CoolifyToken</c>, <c>Platform__ServerUuid</c>), never
/// from a user's form and never stored in the database.
/// </summary>
/// <remarks>
/// All three keys or none. With none, platform mode is simply off. With some, startup fails and names
/// what is missing: options here used to bind with no validation, so a blank secret failed at first
/// use inside whichever feature needed it rather than at boot, where it is one obvious line
/// (docs/gaps/operator-credentials.md).
/// </remarks>
public sealed class PlatformOptions
{
    public const string SectionName = "Platform";

    /// <summary>The platform domain (D-R). Per-app addresses are <c>&lt;app&gt;.deployat.com</c> once plan item 6.6 writes them.</summary>
    public const string DefaultDomain = "deployat.com";

    /// <summary>The operator Coolify's base URL, scheme and host.</summary>
    public string? CoolifyUrl { get; set; }

    /// <summary>The operator Coolify's API token. Needs the write ability; startup proves it has it.</summary>
    public string? CoolifyToken { get; set; }

    /// <summary>The shared server every platform app is placed on (trusted tier, D-Q). The user never picks one.</summary>
    public string? ServerUuid { get; set; }

    public string Domain { get; set; } = DefaultDomain;

    /// <summary>
    /// <c>Platform__DefaultCpus</c>: the CPUs every container on the shared servers may use (plan item
    /// 6.3, D-T), in Docker's notation (<c>"1"</c>, <c>"0.5"</c>). <c>"0"</c> is Coolify's unlimited.
    /// </summary>
    public string DefaultCpus { get; set; } = ContainerLimits.DefaultCpus;

    /// <summary>
    /// <c>Platform__DefaultMemory</c>: the memory every container on the shared servers may use (plan
    /// item 6.3, D-T), in Docker's notation (<c>"1g"</c>, <c>"512m"</c>). <c>"0"</c> is Coolify's unlimited.
    /// </summary>
    public string DefaultMemory { get; set; } = ContainerLimits.DefaultMemory;

    /// <summary>The limits every platform app and database is created with and held to on every deploy.</summary>
    public ContainerLimits ContainerLimits => new(DefaultCpus.Trim(), DefaultMemory.Trim());

    /// <summary>
    /// Where alerts meant for DeployAt's operator go — today, the isolation check finding one user's app
    /// can reach another's (plan item 6.8). Optional and not one of the all-or-none keys: unset, the alert
    /// is logged and recorded in the check's history, and no user is ever emailed in its place.
    /// </summary>
    public string? OperatorEmail { get; set; }

    /// <summary>Every key is set. Says nothing about whether the token works; <c>IPlatformStatus</c> answers that.</summary>
    public bool Enabled => MissingKeys().Count == 0 && AnyKeySet;

    private bool AnyKeySet =>
        !string.IsNullOrWhiteSpace(CoolifyUrl) ||
        !string.IsNullOrWhiteSpace(CoolifyToken) ||
        !string.IsNullOrWhiteSpace(ServerUuid);

    /// <summary>The environment variable names that are unset while another is set; empty when all or none are.</summary>
    public IReadOnlyList<string> MissingKeys()
    {
        if (!AnyKeySet)
        {
            return [];
        }

        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(CoolifyUrl))
        {
            missing.Add($"{SectionName}__{nameof(CoolifyUrl)}");
        }

        if (string.IsNullOrWhiteSpace(CoolifyToken))
        {
            missing.Add($"{SectionName}__{nameof(CoolifyToken)}");
        }

        if (string.IsNullOrWhiteSpace(ServerUuid))
        {
            missing.Add($"{SectionName}__{nameof(ServerUuid)}");
        }

        return missing;
    }

    /// <summary>The operator credentials in the packed form every Coolify call reads. Only for the credential resolver.</summary>
    public string SerializedCoolifyCredentials() =>
        CoolifyCredentialStorage.Serialize(CoolifyUrl!, CoolifyToken!, shared: true, ContainerLimits);
}

/// <summary>
/// Fails startup on a partly configured platform, naming the missing keys and never a value.
/// </summary>
public sealed class PlatformOptionsValidator : IValidateOptions<PlatformOptions>
{
    public ValidateOptionsResult Validate(string? name, PlatformOptions options)
    {
        var missing = options.MissingKeys();
        if (missing.Count > 0)
        {
            return ValidateOptionsResult.Fail(
                $"DeployAt's own servers are partly configured: {string.Join(", ", missing)} " +
                $"{(missing.Count == 1 ? "is" : "are")} not set. Set all of " +
                $"{PlatformOptions.SectionName}__{nameof(PlatformOptions.CoolifyUrl)}, " +
                $"{PlatformOptions.SectionName}__{nameof(PlatformOptions.CoolifyToken)} and " +
                $"{PlatformOptions.SectionName}__{nameof(PlatformOptions.ServerUuid)}, or none of them to turn platform mode off.");
        }

        // Coolify writes both straight into the container's compose (docs/research/coolify-api.md §5),
        // so a value Docker cannot parse would fail every platform deploy at container start, far from
        // the setting that caused it. Checked here, where the key can be named.
        if (!ContainerLimits.IsValidCpus(options.DefaultCpus))
        {
            return ValidateOptionsResult.Fail(
                $"{PlatformOptions.SectionName}__{nameof(PlatformOptions.DefaultCpus)} is not a CPU count Docker reads, such as 1 or 0.5.");
        }

        if (!ContainerLimits.IsValidMemory(options.DefaultMemory))
        {
            return ValidateOptionsResult.Fail(
                $"{PlatformOptions.SectionName}__{nameof(PlatformOptions.DefaultMemory)} is not a memory size Docker reads, such as 1g or 512m.");
        }

        if (options.Enabled)
        {
            try
            {
                CoolifyCredentialStorage.NormalizeInstanceUrl(options.CoolifyUrl!);
            }
            catch (ArgumentException)
            {
                return ValidateOptionsResult.Fail(
                    $"{PlatformOptions.SectionName}__{nameof(PlatformOptions.CoolifyUrl)} is not an http or https URL.");
            }
        }

        return ValidateOptionsResult.Success;
    }
}
