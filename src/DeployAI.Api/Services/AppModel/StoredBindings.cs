using System.Text.Json;
using System.Text.Json.Serialization;
using DeployAI.Core.AppSpec;

namespace DeployAI.Api.Services.AppModel;

/// <summary>
/// The one JSON shape a service's env bindings are stored in (<c>Service.EnvBindingsJson</c>): written by
/// <see cref="ServiceEnvironmentWriter"/> on every deploy (plan item 3.9), read by it and by
/// <see cref="DeployOrder"/> at trigger time (3.10). Kept in one place so the reader and the writer cannot
/// drift apart and leave every stored row unreadable to one of them.
/// </summary>
public static class StoredBindings
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    /// <summary>Serializes <paramref name="bindings"/> as stored: camelCase properties, camelCase enum names.</summary>
    public static string Serialize(IReadOnlyList<EnvBinding> bindings) => JsonSerializer.Serialize(bindings, Options);

    /// <summary>
    /// Reads stored bindings. Nothing stored (null, blank, <c>[]</c>) is an empty list and <c>true</c>;
    /// JSON that does not parse as bindings is <c>false</c> with an empty list, so a caller can tell a
    /// service with no bindings from one whose bindings could not be read. Never throws.
    /// </summary>
    public static bool TryParse(string? json, out IReadOnlyList<EnvBinding> bindings)
    {
        bindings = [];
        if (string.IsNullOrWhiteSpace(json))
        {
            return true;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<List<EnvBinding>>(json, Options);
            if (parsed is null || parsed.Any(b => b is null))
            {
                return false;
            }

            bindings = parsed;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }
}
