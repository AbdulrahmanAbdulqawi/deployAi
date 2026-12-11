using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeployAI.Core.Providers;

/// <summary>
/// Coolify needs both an instance URL and an API token to make any request, unlike other providers
/// which store a single opaque token - this packs both into the single string
/// <see cref="ProviderCredentials.Token"/> field (as JSON) so Coolify fits the same storage shape
/// as every other provider's credential.
/// </summary>
public static class CoolifyCredentialStorage
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    /// <summary>Checks whether a stored token string is a serialized Coolify credentials payload (vs. a plain opaque token).</summary>
    public static bool IsCoolifyPayload(string token) =>
        token.TrimStart().StartsWith("{", StringComparison.Ordinal);

    /// <summary>Serializes an instance URL and API token into the packed string stored as a credential's token.</summary>
    public static string Serialize(string instanceUrl, string apiToken) =>
        JsonSerializer.Serialize(new StoredCoolifyCredentials
        {
            InstanceUrl = NormalizeInstanceUrl(instanceUrl),
            ApiToken = apiToken.Trim()
        }, JsonOptions);

    /// <summary>
    /// As <see cref="Serialize(string, string)"/>, marking a Coolify shared by several DeployAt users
    /// (DeployAt's own servers, plan item 6.1), where a resource found by name may be another tenant's.
    /// </summary>
    public static string Serialize(string instanceUrl, string apiToken, bool shared) =>
        JsonSerializer.Serialize(new StoredCoolifyCredentials
        {
            InstanceUrl = NormalizeInstanceUrl(instanceUrl),
            ApiToken = apiToken.Trim(),
            Shared = shared
        }, JsonOptions);

    /// <summary>
    /// As <see cref="Serialize(string, string, bool)"/>, carrying the container limits DeployAt puts on
    /// everything it runs there (plan item 6.3). Written only by the platform resolver, so a Coolify a
    /// user connected never has its limits touched.
    /// </summary>
    public static string Serialize(string instanceUrl, string apiToken, bool shared, ContainerLimits? limits) =>
        Serialize(instanceUrl, apiToken, shared, limits, destinationUuid: null);

    /// <summary>
    /// As <see cref="Serialize(string, string, bool)"/>, also naming the destination (private Docker
    /// network) every resource created through this payload is placed on (plan item 6.2): the user's
    /// own network on DeployAt's servers.
    /// </summary>
    public static string Serialize(string instanceUrl, string apiToken, bool shared, string? destinationUuid) =>
        Serialize(instanceUrl, apiToken, shared, limits: null, destinationUuid);

    /// <summary>
    /// The platform payload in full: DeployAt's container limits (6.3) and the user's own destination
    /// (6.2), both carried so every create read through it applies both.
    /// </summary>
    public static string Serialize(
        string instanceUrl, string apiToken, bool shared, ContainerLimits? limits, string? destinationUuid) =>
        JsonSerializer.Serialize(new StoredCoolifyCredentials
        {
            InstanceUrl = NormalizeInstanceUrl(instanceUrl),
            ApiToken = apiToken.Trim(),
            Shared = shared,
            Limits = limits,
            DestinationUuid = string.IsNullOrWhiteSpace(destinationUuid) ? null : destinationUuid.Trim()
        }, JsonOptions);

    /// <summary>
    /// The limits to put on every container this connection creates or deploys: those of DeployAt's
    /// own servers, or null for any other Coolify — including one whose payload names limits without
    /// being shared, because a Coolify the user connected is theirs to size.
    /// </summary>
    public static ContainerLimits? PlatformLimitsOf(string? token) =>
        string.IsNullOrWhiteSpace(token) || TryParse(token) is not { Shared: true, Limits: { } limits }
            ? null
            : limits;

    /// <summary>Parses a stored token string back into instance URL + API token, or null if it isn't a valid Coolify payload.</summary>
    public static StoredCoolifyCredentials? TryParse(string token)
    {
        if (!IsCoolifyPayload(token))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<StoredCoolifyCredentials>(token, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Validates and normalizes a Coolify instance URL to its scheme+host+port, trimming any path.</summary>
    public static string NormalizeInstanceUrl(string instanceUrl)
    {
        if (string.IsNullOrWhiteSpace(instanceUrl))
        {
            throw new ArgumentException("Coolify instance URL is required.", nameof(instanceUrl));
        }

        var trimmed = instanceUrl.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            throw new ArgumentException("Coolify instance URL must be a valid absolute URL.", nameof(instanceUrl));
        }

        if (uri.Scheme is not "http" and not "https")
        {
            throw new ArgumentException("Coolify instance URL must use http or https.", nameof(instanceUrl));
        }

        return uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
    }

    /// <summary>A Coolify connection's instance URL and API token, as decoded from a stored credential.</summary>
    public sealed class StoredCoolifyCredentials
    {
        [JsonPropertyName("instanceUrl")]
        public string InstanceUrl { get; set; } = string.Empty;

        [JsonPropertyName("apiToken")]
        public string ApiToken { get; set; } = string.Empty;

        /// <summary>
        /// Several DeployAt users share this Coolify. Never stored in a user's row: only the platform
        /// resolver writes it, from configuration. Omitted when false, so every stored payload is unchanged.
        /// </summary>
        [JsonPropertyName("shared")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool Shared { get; set; }

        /// <summary>
        /// The container limits of DeployAt's own servers (plan item 6.3); null, and omitted, everywhere
        /// else. Read through <see cref="PlatformLimitsOf"/>, which ignores it unless <see cref="Shared"/>.
        /// </summary>
        [JsonPropertyName("limits")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public ContainerLimits? Limits { get; set; }

        /// <summary>
        /// The destination new resources go on when nothing beside them says otherwise (plan item 6.2).
        /// Like <see cref="Shared"/>, written only by the platform resolver; omitted when null.
        /// </summary>
        [JsonPropertyName("destinationUuid")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? DestinationUuid { get; set; }
    }
}
