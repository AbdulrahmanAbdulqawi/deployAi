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

    /// <summary>
    /// The platform domain (D-R), <c>Platform__Domain</c>. Every platform app gets <c>&lt;label&gt;.deployat.com</c>
    /// (plan item 6.6, naming rule in <c>PlatformAppLabel</c>) once <see cref="DnsProvider"/> is set.
    /// </summary>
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

    // ---- Dedicated servers (plan item 6.5, D-Q). Each names an object already stored in the
    // operator's Coolify; none is a secret, and none is ever typed by a user.

    /// <summary>The Coolify cloud-provider token (Hetzner) a dedicated server is bought with: <c>Platform__HetznerCloudTokenUuid</c>.</summary>
    public string? HetznerCloudTokenUuid { get; set; }

    /// <summary>The Coolify private key Coolify reaches a dedicated server with: <c>Platform__PrivateKeyUuid</c>.</summary>
    public string? PrivateKeyUuid { get; set; }

    /// <summary>The Hetzner server type, such as <c>cx22</c>: <c>Platform__DedicatedServerType</c>.</summary>
    public string? DedicatedServerType { get; set; }

    /// <summary>The Hetzner location, such as <c>nbg1</c>: <c>Platform__DedicatedLocation</c>.</summary>
    public string? DedicatedLocation { get; set; }

    /// <summary>The Hetzner image id, a whole number (Coolify takes the id, not a name): <c>Platform__DedicatedImageId</c>.</summary>
    public string? DedicatedImageId { get; set; }

    /// <summary>Optional Hetzner firewall ids, comma-separated: <c>Platform__DedicatedFirewallIds</c>.</summary>
    public string? DedicatedFirewallIds { get; set; }

    /// <summary>
    /// The DeployAt user ids allowed to switch a dedicated server on, comma-separated:
    /// <c>Platform__OperatorUserIds</c>. DeployAt has no admin role; this is the smallest gate that is not
    /// "anyone signed in".
    /// </summary>
    public string? OperatorUserIds { get; set; }

    /// <summary>Platform mode is on and every dedicated-server key is set.</summary>
    public bool DedicatedEnabled => Enabled && DedicatedKeys().All(k => !string.IsNullOrWhiteSpace(k.Value));

    /// <summary>The dedicated-server keys unset while another is set; empty when all or none are.</summary>
    public IReadOnlyList<string> MissingDedicatedKeys()
    {
        var keys = DedicatedKeys();
        return keys.Any(k => !string.IsNullOrWhiteSpace(k.Value))
            ? keys.Where(k => string.IsNullOrWhiteSpace(k.Value)).Select(k => $"{SectionName}__{k.Name}").ToList()
            : [];
    }

    /// <summary>Every dedicated-server key, for "what is missing" when none is set at all.</summary>
    public IReadOnlyList<string> DedicatedKeyNames() => DedicatedKeys().Select(k => $"{SectionName}__{k.Name}").ToList();

    /// <summary>The configured image id; only meaningful when <see cref="DedicatedEnabled"/>.</summary>
    public long ImageId() => long.TryParse(DedicatedImageId?.Trim(), out var id) ? id : 0;

    /// <summary>The configured firewall ids, none when unset. Unparsable entries fail startup, so none reach here.</summary>
    public IReadOnlyList<long> FirewallIds() =>
        SplitList(DedicatedFirewallIds).Select(v => long.TryParse(v, out var id) ? id : 0).Where(id => id > 0).ToList();

    /// <summary>Whether <paramref name="userId"/> is one of <see cref="OperatorUserIds"/>.</summary>
    public bool IsOperator(Guid? userId) =>
        userId is { } id && id != Guid.Empty &&
        SplitList(OperatorUserIds).Any(v => Guid.TryParse(v, out var listed) && listed == id);

    private IReadOnlyList<(string Name, string? Value)> DedicatedKeys() =>
    [
        (nameof(HetznerCloudTokenUuid), HetznerCloudTokenUuid),
        (nameof(PrivateKeyUuid), PrivateKeyUuid),
        (nameof(DedicatedServerType), DedicatedServerType),
        (nameof(DedicatedLocation), DedicatedLocation),
        (nameof(DedicatedImageId), DedicatedImageId),
    ];

    internal static IEnumerable<string> SplitList(string? value) =>
        (value ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>
    /// The Coolify uuid of DeployAt's one GitHub App (plan item 6.7): the source every app on DeployAt's
    /// servers builds through, whatever a client sends. Registering that app in Coolify is the one
    /// operator step (docs/platform-operator-setup.md). Unset, DeployAt's servers are reported unavailable
    /// rather than failing startup, so the rest of DeployAt keeps serving while the operator sets it.
    /// </summary>
    public string? GithubAppUuid { get; set; }

    /// <summary>
    /// Where a user installs that app on their repositories, e.g.
    /// <c>https://github.com/apps/deployat/installations/new</c>. Optional: derived from the name Coolify
    /// lists when unset, which is right only when that name is the app's name on GitHub.
    /// </summary>
    public string? GithubAppInstallUrl { get; set; }

    /// <summary>
    /// The DNS provider hosting the platform domain's zone (plan item 6.6), by its provider name:
    /// <c>cloudflare</c> or <c>porkbun</c> today. <c>Platform__DnsProvider</c>.
    /// </summary>
    /// <remarks>
    /// Which provider hosts deployat.com is not recorded anywhere in the repository, so the per-app records
    /// are written through whichever <c>IDnsZoneProvider</c> this names — the same providers a user connects,
    /// fed from environment variables instead of a stored credential (D-S).
    /// </remarks>
    public string? DnsProvider { get; set; }

    /// <summary>
    /// The provider's credential fields, keyed as its <c>CredentialFields</c> name them:
    /// <c>Platform__DnsCredentials__token</c> for Cloudflare; <c>Platform__DnsCredentials__apiKey</c> and
    /// <c>Platform__DnsCredentials__secretApiKey</c> for Porkbun. Never stored, never typed into a form.
    /// </summary>
    public Dictionary<string, string> DnsCredentials { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Both DNS keys are set. Says nothing about whether the provider accepts them.</summary>
    public bool DnsConfigured =>
        !string.IsNullOrWhiteSpace(DnsProvider) && DnsCredentials.Values.Any(v => !string.IsNullOrWhiteSpace(v));

    /// <summary>The platform domain lowercased, without surrounding dots or spaces.</summary>
    public string NormalizedDomain => (Domain ?? string.Empty).Trim().Trim('.').ToLowerInvariant();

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

    /// <summary>
    /// As <see cref="SerializedCoolifyCredentials()"/> (limits included), placing what is created through
    /// it on one user's destination (plan item 6.2).
    /// </summary>
    public string SerializedCoolifyCredentials(string? destinationUuid) =>
        CoolifyCredentialStorage.Serialize(CoolifyUrl!, CoolifyToken!, shared: true, ContainerLimits, destinationUuid);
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

        var hasProvider = !string.IsNullOrWhiteSpace(options.DnsProvider);
        var hasCredentials = options.DnsCredentials.Values.Any(v => !string.IsNullOrWhiteSpace(v));
        if (hasProvider && !hasCredentials)
        {
            return ValidateOptionsResult.Fail(
                $"{PlatformOptions.SectionName}__{nameof(PlatformOptions.DnsProvider)} is set but no " +
                $"{PlatformOptions.SectionName}__{nameof(PlatformOptions.DnsCredentials)}__<field> is. Set the " +
                "provider's credential fields, or unset the provider to leave apps on their server addresses.");
        }

        if (hasCredentials && !hasProvider)
        {
            return ValidateOptionsResult.Fail(
                $"{PlatformOptions.SectionName}__{nameof(PlatformOptions.DnsCredentials)} is set but " +
                $"{PlatformOptions.SectionName}__{nameof(PlatformOptions.DnsProvider)} is not, so DeployAt cannot " +
                "tell which DNS provider they are for.");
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

        // Dedicated servers (plan item 6.5): all five or none, like the three above, and the ids Coolify
        // takes as numbers must be numbers. A wrong one would otherwise surface as a Coolify validation
        // error on the first user's server, after the operator had switched it on.
        var missingDedicated = options.MissingDedicatedKeys();
        if (missingDedicated.Count > 0)
        {
            return ValidateOptionsResult.Fail(
                $"Dedicated servers are partly configured: {string.Join(", ", missingDedicated)} " +
                $"{(missingDedicated.Count == 1 ? "is" : "are")} not set. Set all of " +
                $"{string.Join(", ", options.DedicatedKeyNames())}, or none of them to leave dedicated servers off.");
        }

        if (!options.Enabled && !string.IsNullOrWhiteSpace(options.HetznerCloudTokenUuid))
        {
            return ValidateOptionsResult.Fail(
                "Dedicated servers are configured but DeployAt's own servers are not: they are created through " +
                $"{PlatformOptions.SectionName}__{nameof(PlatformOptions.CoolifyUrl)}'s Coolify, so set the platform keys too, or remove the dedicated ones.");
        }

        if (!string.IsNullOrWhiteSpace(options.DedicatedImageId) &&
            !(long.TryParse(options.DedicatedImageId.Trim(), out var image) && image > 0))
        {
            return ValidateOptionsResult.Fail(
                $"{PlatformOptions.SectionName}__{nameof(PlatformOptions.DedicatedImageId)} must be the Hetzner image's numeric id (Coolify takes the id, not a name such as ubuntu-24.04).");
        }

        if (PlatformOptions.SplitList(options.DedicatedFirewallIds).Any(v => !(long.TryParse(v, out var id) && id > 0)))
        {
            return ValidateOptionsResult.Fail(
                $"{PlatformOptions.SectionName}__{nameof(PlatformOptions.DedicatedFirewallIds)} must be Hetzner firewall ids, comma-separated.");
        }

        if (PlatformOptions.SplitList(options.OperatorUserIds).Any(v => !Guid.TryParse(v, out _)))
        {
            return ValidateOptionsResult.Fail(
                $"{PlatformOptions.SectionName}__{nameof(PlatformOptions.OperatorUserIds)} must be DeployAt user ids, comma-separated.");
        }

        return ValidateOptionsResult.Success;
    }
}
