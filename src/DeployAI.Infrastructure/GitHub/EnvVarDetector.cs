using System.Text.Json;
using System.Text.RegularExpressions;
using DeployAI.Core.Deployments.Graph;

namespace DeployAI.Infrastructure.GitHub;

/// <summary>
/// The files an env scan can draw on. All optional — callers pass whatever the repo has.
/// </summary>
public sealed record EnvScanInputs(
    string? ComposeContent = null,
    IReadOnlyList<string>? DockerfileContents = null,
    string? DotEnvExampleContent = null,
    string? AppsettingsContent = null,
    string? ReadmeContent = null,
    IReadOnlyList<string>? GithubWorkflowContents = null,
    IReadOnlyList<string>? SourceContents = null);

/// <summary>
/// What a scan found, and what it was able to look at.
/// </summary>
/// <remarks>
/// The coverage is not decoration. An empty result has two very different meanings — "this repo
/// genuinely declares no configuration" and "none of the files I read exist here" — and they were
/// indistinguishable to callers. A deploy went out on the second: detection returned nothing for a
/// repo whose API reads Jwt settings, the wizard skipped its environment step because there was
/// nothing to show, and the container then died on startup with "Jwt configuration missing",
/// restarting until Coolify gave up at 10 attempts. Returning the sources makes the difference
/// visible, and <see cref="IsInconclusive"/> names the case that must never pass silently.
/// </remarks>
public sealed record EnvScanResult(
    IReadOnlyList<DetectedEnvVar> Variables,
    IReadOnlyList<string> SourcesRead,
    IReadOnlyList<string> SourcesMissing)
{
    /// <summary>
    /// Nothing was found and nothing was read. This is an absence of evidence, not evidence that
    /// the app needs no configuration, and callers must not treat it as the latter.
    /// </summary>
    public bool IsInconclusive => Variables.Count == 0 && SourcesRead.Count == 0;
}

public interface IEnvVarDetector
{
    EnvScanResult Detect(EnvScanInputs inputs);
}

/// <summary>
/// Language-agnostic env-var detection: the same variable is recognized whether it appears as
/// a compose ${VAR}, a Dockerfile ARG/ENV, a .env.example line, an empty appsettings value, a
/// README snippet, or a CI secret. Mentions are merged per name, classified (secret? which
/// smart-fill category?), and platform-injected names are dropped — asking the user to type
/// COOLIFY_URL or NODE_ENV is noise at best and a footgun at worst.
/// </summary>
public sealed partial class EnvVarDetector : IEnvVarDetector
{
    /// <summary>Injected by the platform or runtime; never something to ask a user for.</summary>
    private static readonly string[] ExcludedPrefixes =
        ["COOLIFY_", "SERVICE_FQDN_", "SERVICE_URL_", "GITHUB_", "VERCEL_", "RAILWAY_"];

    // NEXT_RUNTIME is set by Next.js itself ("nodejs" or "edge"); the Next.js test app's instrumentation.js
    // reads it and Settings asked the user to type it (2026-12-15).
    private static readonly string[] ExcludedNames =
        ["NODE_ENV", "ASPNETCORE_ENVIRONMENT", "ASPNETCORE_URLS", "PORT", "TZ", "PATH", "HOME", "NEXT_RUNTIME"];

    public EnvScanResult Detect(EnvScanInputs inputs)
    {
        var read = new List<string>();
        var missing = new List<string>();

        void Note(string source, bool present) => (present ? read : missing).Add(source);

        Note("compose", !string.IsNullOrWhiteSpace(inputs.ComposeContent));
        Note("dockerfile", inputs.DockerfileContents is { Count: > 0 });
        Note("dotenv", !string.IsNullOrWhiteSpace(inputs.DotEnvExampleContent));
        Note("appsettings", !string.IsNullOrWhiteSpace(inputs.AppsettingsContent));
        Note("readme", !string.IsNullOrWhiteSpace(inputs.ReadmeContent));
        Note("workflows", inputs.GithubWorkflowContents is { Count: > 0 });
        Note("source", inputs.SourceContents is { Count: > 0 });

        var mentions = new List<(string Name, string? Default, string Source)>();

        mentions.AddRange(ScanCompose(inputs.ComposeContent));
        foreach (var dockerfile in inputs.DockerfileContents ?? [])
        {
            mentions.AddRange(ScanDockerfile(dockerfile));
        }

        mentions.AddRange(ScanDotEnv(inputs.DotEnvExampleContent));
        mentions.AddRange(ScanAppsettings(inputs.AppsettingsContent));
        mentions.AddRange(ScanReadme(inputs.ReadmeContent));
        foreach (var workflow in inputs.GithubWorkflowContents ?? [])
        {
            mentions.AddRange(ScanGithubActions(workflow));
        }

        foreach (var source in inputs.SourceContents ?? [])
        {
            mentions.AddRange(ScanSource(source));
        }

        var variables = mentions
            .Where(m => !IsExcluded(m.Name))
            .GroupBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var name = group.First().Name;
                var defaultValue = group.Select(m => m.Default).FirstOrDefault(d => !string.IsNullOrEmpty(d));
                // Code that reads a setting with a fallback copes without it, even when the fallback is
                // not a literal this scan can show (os.LookupEnv, process.env.X || computed).
                var copesWithout = group.Any(m => m.Source == SourceKey && m.Default is not null);
                return new DetectedEnvVar(
                    name,
                    IsSecret: LooksSecret(name),
                    HasDefault: defaultValue is not null || copesWithout,
                    DefaultValue: defaultValue,
                    Category: Classify(name),
                    Sources: group.Select(m => m.Source).Distinct().ToArray());
            })
            // Required-and-secret first: that is what the user must act on.
            .OrderByDescending(v => v.IsSecret && !v.HasDefault)
            .ThenBy(v => v.HasDefault)
            .ThenBy(v => v.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new EnvScanResult(variables, read, missing);
    }

    private const string SourceKey = "source";

    /// <summary>
    /// The settings an app's own code reads: Go's <c>os.Getenv</c>/<c>os.LookupEnv</c>, Python's
    /// <c>os.environ</c>/<c>os.getenv</c>, Node's <c>process.env</c>, PHP's <c>env()</c>/<c>getenv()</c>,
    /// Ruby's <c>ENV</c>. A read with a fallback is optional, with the fallback as its default when it is a
    /// literal; a read with none is required.
    /// </summary>
    /// <remarks>
    /// A Go test app that refused to start without ADMIN_EMAIL and ADMIN_PASSWORD (2026-12-15) declared them
    /// nowhere but in its code, so a scan of configuration files found nothing to ask for. Upper-case names
    /// only: lower-case keys in these shapes are nearly always something else, and a wrong question costs
    /// more than a missed one -- the app names a missed one itself when it stops (needs settings).
    /// </remarks>
    internal static IEnumerable<(string, string?, string)> ScanSource(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            yield break;
        }

        foreach (Match match in SourceRequiredRegex().Matches(content))
        {
            yield return (match.Groups["name"].Value, null, SourceKey);
        }

        foreach (Match match in SourceWithFallbackRegex().Matches(content))
        {
            var fallback = match.Groups["def"];
            // A read that may have a fallback but has none here (process.env.X alone, ENV.fetch("X")) is required.
            if (!fallback.Success && match.Groups["optional"].Success is false)
            {
                yield return (match.Groups["name"].Value, null, SourceKey);
                continue;
            }

            yield return (match.Groups["name"].Value, Literal(fallback.Success ? fallback.Value : null), SourceKey);
        }
    }

    /// <summary>A quoted literal's text; anything else (a variable, an expression) is an unknown fallback, "".</summary>
    private static string Literal(string? fallback)
    {
        var value = (fallback ?? string.Empty).Trim();
        return value.Length >= 2 && value[0] is '"' or '\'' or '`' && value[^1] == value[0]
            ? value[1..^1]
            : string.Empty;
    }

    /// <summary>${VAR}, ${VAR:-default}, ${VAR:?message}.</summary>
    internal static IEnumerable<(string, string?, string)> ScanCompose(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            yield break;
        }

        foreach (Match match in ComposeVarRegex().Matches(content))
        {
            var defaultValue = match.Groups["def"].Success ? match.Groups["def"].Value : null;
            yield return (match.Groups["name"].Value, defaultValue, "compose");
        }
    }

    /// <summary>ARG NAME[=default] and ENV NAME=value. An ENV with a value counts as a default.</summary>
    internal static IEnumerable<(string, string?, string)> ScanDockerfile(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            yield break;
        }

        foreach (Match match in DockerfileVarRegex().Matches(content))
        {
            var value = match.Groups["val"].Success ? match.Groups["val"].Value.Trim('"') : null;
            yield return (match.Groups["name"].Value, string.IsNullOrEmpty(value) ? null : value, "dockerfile");
        }
    }

    /// <summary>KEY=value lines; an empty value marks the variable as required.</summary>
    internal static IEnumerable<(string, string?, string)> ScanDotEnv(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            yield break;
        }

        foreach (var line in content.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith('#'))
            {
                continue;
            }

            var match = DotEnvLineRegex().Match(trimmed);
            if (match.Success)
            {
                var value = match.Groups["val"].Value.Trim().Trim('"', '\'');
                // Placeholders ("changeme", "your-key-here") are instructions, not defaults.
                var isPlaceholder = PlaceholderRegex().IsMatch(value);
                yield return (match.Groups["name"].Value, value.Length > 0 && !isPlaceholder ? value : null, "dotenv");
            }
        }
    }

    /// <summary>
    /// Leaf keys whose committed value the deployment cannot keep, as Section__Key. An empty value
    /// is the .NET convention for "provided by the environment at runtime"; populated values are
    /// real config, and listing them all would bury the ones that matter.
    /// </summary>
    /// <remarks>
    /// Empty is not the only such value. A placeholder ("your-github-client-id",
    /// "change-this-…-for-development") is the same declaration written as an instruction, and a
    /// localhost address cannot be right inside a deployed container. DeployAt's own API commits
    /// all three and nothing empty, so a scan of empty values alone found two of its settings and
    /// would have run it in production on the JWT secret in its public repository.
    /// </remarks>
    internal static IEnumerable<(string, string?, string)> ScanAppsettings(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            yield break;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(content);
        }
        catch (JsonException)
        {
            yield break;
        }

        using (document)
        {
            foreach (var name in WalkEmptyLeaves(document.RootElement, prefix: null))
            {
                yield return (name, null, "appsettings");
            }
        }
    }

    private static IEnumerable<string> WalkEmptyLeaves(JsonElement element, string? prefix)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            yield break;
        }

        foreach (var property in element.EnumerateObject())
        {
            // Logging levels etc. are framework noise, never user-supplied runtime config.
            if (prefix is null && property.Name is "Logging" or "AllowedHosts")
            {
                continue;
            }

            var name = prefix is null ? property.Name : $"{prefix}__{property.Name}";

            if (property.Value.ValueKind == JsonValueKind.Object)
            {
                foreach (var nested in WalkEmptyLeaves(property.Value, name))
                {
                    yield return nested;
                }
            }
            else if (property.Value.ValueKind == JsonValueKind.String &&
                     IsNotADeployableValue(property.Value.GetString()))
            {
                yield return name;
            }
        }
    }

    /// <summary>KEY=value lines inside fenced code blocks — the "set these" section of a README.</summary>
    internal static IEnumerable<(string, string?, string)> ScanReadme(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            yield break;
        }

        var inFence = false;
        foreach (var line in content.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("```"))
            {
                inFence = !inFence;
                continue;
            }

            if (!inFence)
            {
                continue;
            }

            var match = DotEnvLineRegex().Match(trimmed);
            if (match.Success)
            {
                yield return (match.Groups["name"].Value, null, "readme");
            }
        }
    }

    /// <summary>${{ secrets.NAME }} references in workflows — deploy-time config by definition.</summary>
    internal static IEnumerable<(string, string?, string)> ScanGithubActions(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            yield break;
        }

        foreach (Match match in ActionsSecretRegex().Matches(content))
        {
            yield return (match.Groups["name"].Value, null, "github-actions");
        }
    }

    public static bool LooksSecret(string name) => SecretNameRegex().IsMatch(name);

    private static bool IsNotADeployableValue(string? value) =>
        string.IsNullOrEmpty(value) ||
        PlaceholderRegex().IsMatch(value.Trim()) ||
        LocalhostRegex().IsMatch(value);

    /// <summary>
    /// Order matters: Storage and Database are checked before Domain, because DATABASE_URL and
    /// STORAGE_ENDPOINT would otherwise be misfiled by their URL-ish suffixes.
    /// </summary>
    public static EnvVarCategory Classify(string name)
    {
        if (StorageNameRegex().IsMatch(name))
        {
            return EnvVarCategory.Storage;
        }

        if (DatabaseNameRegex().IsMatch(name))
        {
            return EnvVarCategory.Database;
        }

        if (name.Contains("ADMIN_EMAIL", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Admin__Email", StringComparison.OrdinalIgnoreCase))
        {
            return EnvVarCategory.AdminEmail;
        }

        if (DomainNameRegex().IsMatch(name))
        {
            return EnvVarCategory.Domain;
        }

        return EnvVarCategory.Generic;
    }

    /// <remarks>
    /// A prefix followed by a second underscore is a .NET configuration section, not a platform
    /// variable: <c>GitHub__ClientId</c> is the app's own OAuth setting, and matching it against
    /// <c>GITHUB_</c> (meant for Actions' GITHUB_SHA and friends) hid every app's GitHub settings.
    /// </remarks>
    private static bool IsExcluded(string name) =>
        ExcludedNames.Contains(name, StringComparer.OrdinalIgnoreCase) ||
        ExcludedPrefixes.Any(prefix =>
            name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
            !(name.Length > prefix.Length && name[prefix.Length] == '_'));

    [GeneratedRegex(@"\$\{(?<name>[A-Za-z_][A-Za-z0-9_]*)(?::-(?<def>[^}]*))?(?::\?[^}]*)?\}")]
    private static partial Regex ComposeVarRegex();

    [GeneratedRegex(@"^\s*(?:ARG|ENV)\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)(?:[=\s](?<val>[^\s#]+))?", RegexOptions.Multiline)]
    private static partial Regex DockerfileVarRegex();

    [GeneratedRegex(@"^(?<name>[A-Za-z_][A-Za-z0-9_]*)=(?<val>.*)$")]
    private static partial Regex DotEnvLineRegex();

    /// <summary>Reads with no way to fall back: Go's Getenv, Python's environ[...].</summary>
    [GeneratedRegex(
        @"\bos\.Getenv\(\s*""(?<name>[A-Z][A-Z0-9_]*)""\s*\)"
        + @"|\bos\.environ\[\s*['""](?<name>[A-Z][A-Z0-9_]*)['""]\s*\]")]
    private static partial Regex SourceRequiredRegex();

    /// <summary>
    /// Reads that may carry a fallback. <c>optional</c> marks a form that copes without the setting even with no
    /// fallback written (Go's LookupEnv, Python's get/getenv); <c>def</c> is the fallback when one is written.
    /// </summary>
    [GeneratedRegex(
        @"\bos\.(?<optional>LookupEnv)\(\s*""(?<name>[A-Z][A-Z0-9_]*)""\s*\)"
        + @"|\bos\.(?<optional>environ\.get|getenv)\(\s*['""](?<name>[A-Z][A-Z0-9_]*)['""]\s*(?:,\s*(?<def>[^)]*?))?\s*\)"
        + @"|\bprocess\.env(?:\.(?<name>[A-Z][A-Z0-9_]*)|\[\s*['""](?<name>[A-Z][A-Z0-9_]*)['""]\s*\])(?:\s*(?:\|\||\?\?)\s*(?<def>'[^']*'|""[^""]*""|`[^`]*`|[\w.]+))?"
        + @"|\b(?:env|getenv)\(\s*['""](?<name>[A-Z][A-Z0-9_]*)['""]\s*(?:,\s*(?<def>[^)]*?))?\s*\)"
        + @"|\bENV\[\s*['""](?<name>[A-Z][A-Z0-9_]*)['""]\s*\](?:\s*\|\|\s*(?<def>'[^']*'|""[^""]*""|[\w.]+))?"
        + @"|\bENV\.fetch\(\s*['""](?<name>[A-Z][A-Z0-9_]*)['""]\s*(?:,\s*(?<def>[^)]*?))?\s*\)")]
    private static partial Regex SourceWithFallbackRegex();

    [GeneratedRegex(@"\$\{\{\s*secrets\.(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*\}\}")]
    private static partial Regex ActionsSecretRegex();

    [GeneratedRegex(@"(KEY|SECRET|PASSWORD|TOKEN|CREDENTIAL|PWD)", RegexOptions.IgnoreCase)]
    private static partial Regex SecretNameRegex();

    [GeneratedRegex(@"(STORAGE_|Storage__|^S3_|^AWS_|BUCKET)", RegexOptions.IgnoreCase)]
    private static partial Regex StorageNameRegex();

    [GeneratedRegex(@"(DATABASE|ConnectionStrings|CONNECTION_STRING|^REDIS)", RegexOptions.IgnoreCase)]
    private static partial Regex DatabaseNameRegex();

    [GeneratedRegex(@"(ORIGIN|_URL$|BASE_URL|FQDN|DOMAIN)", RegexOptions.IgnoreCase)]
    private static partial Regex DomainNameRegex();

    [GeneratedRegex(@"^(change[-_]?me.*|change[-_]this.*|replace[-_]?me.*|your[-_].*|<.*>|xxx+|\.\.\.|todo)$", RegexOptions.IgnoreCase)]
    private static partial Regex PlaceholderRegex();

    /// <summary>
    /// localhost or loopback as a host — in a URL, a connection string's Host=, or host:port — but
    /// not as a mail domain: deployai@localhost is an address, not somewhere to connect.
    /// </summary>
    [GeneratedRegex(@"(?<![@\w.-])(localhost|127\.0\.0\.1)(?![\w.-])", RegexOptions.IgnoreCase)]
    private static partial Regex LocalhostRegex();
}
