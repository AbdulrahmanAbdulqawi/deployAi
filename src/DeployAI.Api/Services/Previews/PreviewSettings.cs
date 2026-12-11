using System.Text.RegularExpressions;
using DeployAI.Api.Services.AppModel;
using DeployAI.Core.AppSpec;
using DeployAI.Core.Providers;

namespace DeployAI.Api.Services.Previews;

/// <summary>What one preview service's settings are built from (plan item 5.6).</summary>
/// <param name="Production">The production app's settings as the provider holds them; null when they could not be read.</param>
/// <param name="Bindings">The service's settings bound from references, as the app model stored them.</param>
/// <param name="Resolved">Those bindings resolved against the preview's own hosts; null when they could not be resolved.</param>
/// <param name="UserSecretKeys">Keys the user stored as secret.</param>
/// <param name="AddressMoves">Each production address of the app and the preview address that replaces it.</param>
public sealed record PreviewSettingsInput(
    IReadOnlyList<ProviderEnvVar>? Production,
    IReadOnlyList<EnvBinding> Bindings,
    ResolvedService? Resolved,
    IReadOnlyCollection<string> UserSecretKeys,
    IReadOnlyDictionary<string, string> AddressMoves);

/// <summary>What a preview service is given, and what was kept from it.</summary>
/// <param name="Writes">The settings written to the preview's app, every one in production scope (is_preview false, stated).</param>
/// <param name="LeftOut">Keys production has that the preview does not get, by name only.</param>
/// <param name="NeedsDatabase">True when something left out is a database connection.</param>
public sealed record PreviewSettingsPlan(
    IReadOnlyList<UpsertProviderEnvVarRequest> Writes,
    IReadOnlyList<string> LeftOut,
    bool NeedsDatabase);

/// <summary>
/// Decides a preview service's settings from production's, without production's secrets (doc 14 DD-11).
/// A preview runs code from a pull request nobody has reviewed yet, so anything that would let it act as
/// production -- a secret, a database or storage connection -- is left out rather than copied, and named
/// (never valued) in its deploy log. Ordinary settings are copied, with production's own addresses moved to
/// the preview's, and settings the app model binds by reference come from the preview's own hosts.
/// </summary>
public static class PreviewSettings
{
    private static readonly HashSet<EnvKeyClass> DatabaseClasses =
    [
        EnvKeyClass.DatabaseUri,
        EnvKeyClass.DotnetConnectionString,
        EnvKeyClass.RedisConnectionString,
        EnvKeyClass.RedisUri,
        EnvKeyClass.MongoUri,
        EnvKeyClass.MySqlUri
    ];

    // A name that says it holds a credential is treated as one whether or not anyone marked it secret:
    // the cost of leaving out an ordinary setting is a preview the user fills in, the cost of copying a
    // credential is production's access handed to unreviewed code.
    private static readonly string[] SecretNameParts =
        ["PASSWORD", "PASSWD", "SECRET", "TOKEN", "APIKEY", "API_KEY", "PRIVATE_KEY", "PRIVATEKEY", "CREDENTIAL"];

    private static readonly string[] StorageNameParts = ["S3_", "AWS_", "STORAGE", "BUCKET", "MINIO"];

    private static readonly Regex UrlWithUserInfo = new(@"^[a-z][a-z0-9+.\-]*://[^/@\s]*:[^/@\s]*@", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ConnectionStringPassword = new(@"(^|;)\s*(password|pwd)\s*=", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static PreviewSettingsPlan Plan(PreviewSettingsInput input)
    {
        var bindings = input.Bindings
            .GroupBy(b => b.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
        var resolved = (input.Resolved?.Env ?? [])
            .GroupBy(e => e.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
        var unresolved = (input.Resolved?.Unresolved ?? [])
            .Select(u => u.Key)
            .ToHashSet(StringComparer.Ordinal);
        var production = (input.Production ?? [])
            .GroupBy(v => v.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
        var userSecrets = input.UserSecretKeys.ToHashSet(StringComparer.OrdinalIgnoreCase);

        var writes = new List<UpsertProviderEnvVarRequest>();
        var leftOut = new SortedSet<string>(StringComparer.Ordinal);

        var keys = production.Keys.Concat(resolved.Keys).Concat(unresolved).Distinct(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            if (bindings.TryGetValue(key, out var binding) &&
                (binding.Secret || binding.Source is ValueSource.Secret or ValueSource.Generated))
            {
                leftOut.Add(key);
                continue;
            }

            if (resolved.TryGetValue(key, out var value))
            {
                // Resolved against the preview's own hosts; production's value for the key is never consulted.
                if (value.Secret)
                {
                    leftOut.Add(key);
                }
                else
                {
                    writes.Add(Write(key, value.Value, value.BuildTime));
                }

                continue;
            }

            if (unresolved.Contains(key) || binding is { Source: ValueSource.Reference })
            {
                // Production's value answers production's reference: a preview that cannot answer its own
                // (no database of its own yet) goes without rather than borrowing production's.
                leftOut.Add(key);
                continue;
            }

            var live = production[key];
            if (IsSecret(live, userSecrets))
            {
                leftOut.Add(key);
                continue;
            }

            writes.Add(Write(key, MoveAddresses(live.Value!, input.AddressMoves), live.IsBuildTime || ProviderEnvVarTypes.IsBuildTime(live.Type)));
        }

        var needsDatabase = leftOut.Any(key => DatabaseClasses.Contains(EnvKeyClassifier.Classify(key)));
        return new PreviewSettingsPlan(writes, leftOut.ToList(), needsDatabase);
    }

    private static UpsertProviderEnvVarRequest Write(string key, string value, bool buildTime) =>
        // No "preview" target: the copy is an application of its own, and its settings are its production
        // scope. The writer states is_preview false on every row rather than leaving Coolify to default it.
        new(key, value, buildTime ? ProviderEnvVarTypes.BuildTime : ProviderEnvVarTypes.Plain, []);

    private static bool IsSecret(ProviderEnvVar live, HashSet<string> userSecrets)
    {
        if (live.ValueHidden || live.Value is null ||
            string.Equals(live.Type, ProviderEnvVarTypes.Secret, StringComparison.OrdinalIgnoreCase) ||
            userSecrets.Contains(live.Key) ||
            DatabaseClasses.Contains(EnvKeyClassifier.Classify(live.Key)))
        {
            return true;
        }

        var upper = live.Key.ToUpperInvariant();
        if (SecretNameParts.Any(upper.Contains) || StorageNameParts.Any(upper.Contains))
        {
            return true;
        }

        return UrlWithUserInfo.IsMatch(live.Value.Trim()) || ConnectionStringPassword.IsMatch(live.Value);
    }

    private static string MoveAddresses(string value, IReadOnlyDictionary<string, string> moves)
    {
        foreach (var (from, to) in moves.OrderByDescending(m => m.Key.Length))
        {
            if (!string.IsNullOrWhiteSpace(from))
            {
                value = value.Replace(from, to, StringComparison.OrdinalIgnoreCase);
            }
        }

        return value;
    }
}
