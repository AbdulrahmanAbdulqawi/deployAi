using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DeployAI.Core.Providers;

namespace DeployAI.Core.Deployments;

/// <summary>
/// Pure fingerprints of what a service release pushed to its provider (plan item 4.1): the settings
/// sent, the environment it ran with, and the image it ran. Equal inputs always produce equal
/// fingerprints, however the inputs were assembled, so "has anything changed since the last release"
/// and "what would a rollback restore" compare strings rather than re-deriving state.
/// </summary>
public static class ReleaseFingerprint
{
    private const string Prefix = "sha256:";

    private static readonly JsonSerializerOptions SettingsJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>
    /// Fingerprints the application settings a release pushed. The request is serialised (camelCase,
    /// nulls omitted), every JSON object is re-emitted with its properties in ordinal order, and the
    /// result is hashed, so the hash does not depend on declaration or construction order.
    /// </summary>
    /// <returns><c>sha256:</c> followed by 64 lowercase hex digits.</returns>
    public static string SettingsHash(UpdateProviderApplicationConfigRequest settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        using var document = JsonSerializer.SerializeToDocument(settings, SettingsJson);
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteCanonical(writer, document.RootElement);
        }

        return Hash(buffer.ToArray());
    }

    /// <summary>
    /// Fingerprints the environment a release ran with: keys sorted ordinal, each written as
    /// <c>key=value\n</c> (a null value written as empty). A key that appears more than once keeps its
    /// last value, the same as the dictionary a provider would end up holding. An empty set hashes to a
    /// fixed value, never null: "no variables" is an answer, not a missing one.
    /// </summary>
    /// <returns><c>sha256:</c> followed by 64 lowercase hex digits.</returns>
    public static string EnvHash(IEnumerable<KeyValuePair<string, string>> env)
    {
        ArgumentNullException.ThrowIfNull(env);

        var lastValueWins = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in env)
        {
            lastValueWins[key] = value ?? string.Empty;
        }

        var text = new StringBuilder();
        foreach (var key in lastValueWins.Keys.Order(StringComparer.Ordinal))
        {
            text.Append(key).Append('=').Append(lastValueWins[key]).Append('\n');
        }

        return Hash(Encoding.UTF8.GetBytes(text.ToString()));
    }

    /// <summary>
    /// The image tag Coolify gives a production git build of this application at this commit:
    /// <c>&lt;application uuid&gt;:&lt;commit sha&gt;</c> (docs/research/coolify-api.md §2.3). Null when
    /// either part is blank, because a tag built from a missing part names no image at all.
    /// </summary>
    public static string? ImageTag(string? providerApplicationId, string? commitSha)
    {
        if (string.IsNullOrWhiteSpace(providerApplicationId) || string.IsNullOrWhiteSpace(commitSha))
        {
            return null;
        }

        return $"{providerApplicationId.Trim()}:{commitSha.Trim()}";
    }

    private static string Hash(byte[] bytes) =>
        Prefix + Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    WriteCanonical(writer, property.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    WriteCanonical(writer, item);
                }
                writer.WriteEndArray();
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }
}
