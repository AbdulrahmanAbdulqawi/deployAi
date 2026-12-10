using DeployAI.Core.AppSpec;
using DeployAI.Core.Deployments;
using DeployAI.Core.Deployments.Graph;
using DeployAI.Infrastructure.GitHub;

namespace DeployAI.Api.Services.AppModel;

/// <summary>What part a service plays in the app, as detection or the user declared it.</summary>
public enum AppServiceRole
{
    Website,
    Server,
    Declared
}

/// <summary>What the env scan of one service read.</summary>
public sealed record AppServiceScan(
    IReadOnlyList<DetectedEnvVar> Variables,
    bool IsInconclusive,
    IReadOnlyList<string> FilesRead)
{
    public static AppServiceScan From(EnvScanResult result) =>
        new(result.Variables, result.IsInconclusive, result.SourcesRead);
}

/// <summary>One service the builder makes bindings for.</summary>
public sealed record AppServiceInput(
    string Name,
    ServiceKind Kind,
    AppServiceRole Role,
    string? Framework = null,
    string? UnitPath = null,
    AppServiceScan? Scan = null,
    DatabaseRequirementProfile? Database = null,
    bool SingleOriginCompose = false,
    string? CronSchedule = null,
    string? StartCommand = null);

/// <summary>Everything <see cref="AppSpecBuilder.Build"/> reads.</summary>
public sealed record AppSpecInputs(
    string EnvironmentName,
    EnvironmentKind EnvironmentKind,
    IReadOnlyList<AppServiceInput> Services,
    IReadOnlyList<DatastoreSpec> Datastores,
    IReadOnlyCollection<string>? UserSetKeys = null);

/// <summary>Why a binding exists, or why one a user might expect does not.</summary>
public sealed record BindingNote(string Service, string? Key, string Why);

/// <summary>The built spec and the notes that explain it.</summary>
public sealed record AppSpecBuildResult(Core.AppSpec.AppSpec Spec, IReadOnlyList<BindingNote> Notes);

/// <summary>
/// Builds an <see cref="Core.AppSpec.AppSpec"/>'s default env bindings from the keys each service was seen
/// to read (plan item 3.7). It replaces two guessed lists: the server CORS keys of
/// <see cref="CrossProviderUrlWiring.ResolveServerCorsEnvKeys"/>, which wrote four names onto every .NET
/// server and was still wrong for an API whose policy bound a fifth (its login failed on CORS while the
/// API logged nothing), and the six database keys of
/// <c>RailwayDatabaseProvisioningService.BuildCoolifyVariableLinks</c>. Those lists survive only where
/// the scan could not read the service, and then a note says so: "found nothing" and "could not look"
/// are different answers here. Pure: no I/O, no database, no DI.
/// </summary>
public static class AppSpecBuilder
{
    /// <summary>The database keys bound when a server's configuration could not be read.</summary>
    internal static readonly IReadOnlyList<string> UnreadDatabaseKeys =
    [
        "DATABASE_URL",
        "ConnectionStrings__Default",
        "ConnectionStrings__DefaultConnection",
        "POSTGRES_URL",
        "ConnectionStrings__Redis",
        "REDIS_URL"
    ];

    private const string PlaceholderWebsiteUrl = "https://website.invalid";
    private const string PlaceholderApiUrl = "https://api.invalid";

    /// <summary>Builds the spec and the notes that explain every binding, and every binding left out.</summary>
    public static AppSpecBuildResult Build(AppSpecInputs inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);

        var notes = new List<BindingNote>();
        var userSet = new HashSet<string>(
            (inputs.UserSetKeys ?? []).Where(k => !string.IsNullOrWhiteSpace(k)).Select(k => k.Trim()),
            StringComparer.OrdinalIgnoreCase);
        var postgres = inputs.Datastores.FirstOrDefault(d => d.Engine == DatastoreEngine.Postgres);
        var redis = inputs.Datastores.FirstOrDefault(d => d.Engine == DatastoreEngine.Redis);

        var websites = inputs.Services.Where(s => s.Role == AppServiceRole.Website).ToList();
        var webServers = inputs.Services.Where(s => s.Role == AppServiceRole.Server && s.Kind == ServiceKind.Web).ToList();
        var website = websites.Count == 1 && webServers.Count == 1 ? websites[0] : null;
        var server = website is null ? null : webServers[0];

        if (website is null && websites.Count + webServers.Count > 0)
        {
            var why = "DeployAt points a website at its API only when the app has exactly one website and one "
                + $"public server; this app has {Describe(websites, "website")} and {Describe(webServers, "public server")}, "
                + "so it wired none of them to each other.";
            foreach (var service in websites.Concat(webServers))
            {
                notes.Add(new BindingNote(service.Name, null, why));
            }
        }

        var services = new List<ServiceSpec>();
        foreach (var service in inputs.Services)
        {
            var env = new BindingSet(service, userSet, notes);

            if (website is not null && server is not null)
            {
                if (ReferenceEquals(service, website))
                {
                    BindWebsiteApiUrl(env, website, server);
                }
                else if (ReferenceEquals(service, server))
                {
                    BindServerCors(env, server, website);
                }
            }

            if (service.Role != AppServiceRole.Website && service.Kind != ServiceKind.Static)
            {
                BindDatabases(env, service, inputs.Services, postgres, redis);
            }

            services.Add(new ServiceSpec(
                service.Name,
                service.Kind,
                service.UnitPath,
                env.Bindings,
                service.CronSchedule,
                service.StartCommand));
        }

        var spec = new Core.AppSpec.AppSpec(inputs.EnvironmentName, inputs.EnvironmentKind, services, inputs.Datastores);
        return new AppSpecBuildResult(spec, notes);
    }

    private static void BindWebsiteApiUrl(BindingSet env, AppServiceInput website, AppServiceInput server)
    {
        if (website.SingleOriginCompose || server.SingleOriginCompose)
        {
            env.Note(null, "The website and its API share one address, so the website needs no API address.");
            return;
        }

        var buildTime = SsrFrontendFrameworks.Inlines(website.Framework);
        var value = Reference(server.Name, ReferenceFields.PublicUrl);
        var scan = website.Scan;

        if (scan is { IsInconclusive: false })
        {
            var detected = scan.Variables
                .Where(v => EnvKeyClassifier.Classify(v.Name) is EnvKeyClass.WebsiteApiUrl or EnvKeyClass.OwnApiUrl)
                .ToList();
            if (detected.Count > 0)
            {
                foreach (var variable in detected)
                {
                    env.Add(variable.Name, value, buildTime, secret: false, DetectedWhy(variable, sharedWith: null));
                }

                return;
            }
        }

        var framework = string.IsNullOrWhiteSpace(website.Framework) ? "this kind of" : website.Framework.Trim();
        var reason = scan is { IsInconclusive: false }
            ? $"No API-address setting found in {FilesRead(scan)}, so DeployAt used the usual names for {framework} websites (framework convention)."
            : $"DeployAt could not read the website's configuration, so DeployAt used the usual names for {framework} websites (framework convention).";
        foreach (var key in CrossProviderUrlWiring.ResolveApiEnvKeys(website.Framework))
        {
            env.Add(key, value, buildTime, secret: false, reason);
        }
    }

    private static void BindServerCors(BindingSet env, AppServiceInput server, AppServiceInput website)
    {
        var origins = Reference(website.Name, ReferenceFields.PublicOrigins);
        var websiteUrl = Reference(website.Name, ReferenceFields.PublicUrl);
        var ownUrl = Reference(server.Name, ReferenceFields.PublicUrl);

        string? ValueFor(EnvKeyClass keyClass) => keyClass switch
        {
            EnvKeyClass.OriginList or EnvKeyClass.OriginIndexed => origins,
            EnvKeyClass.SingleFrontendUrl => websiteUrl,
            EnvKeyClass.OwnApiUrl => ownUrl,
            _ => null
        };

        var scan = server.Scan;
        if (scan is { IsInconclusive: false })
        {
            var bound = false;
            foreach (var variable in scan.Variables)
            {
                var keyClass = EnvKeyClassifier.Classify(variable.Name);
                if (ValueFor(keyClass) is not { } value)
                {
                    continue;
                }

                // Element 0 only: plan item 3.6 expands PUBLIC_ORIGINS into one element per origin.
                var key = keyClass == EnvKeyClass.OriginIndexed && EnvKeyClassifier.TryGetIndexedPrefix(variable.Name, out var prefix)
                    ? $"{prefix}__0"
                    : variable.Name;
                env.Add(key, value, buildTime: false, secret: false, DetectedWhy(variable, sharedWith: null));
                bound = true;
            }

            if (!bound)
            {
                env.Note(null, $"No CORS or frontend-URL setting found in {FilesRead(scan)}, so DeployAt set none: "
                    + "the server does not appear to restrict which websites may call it.");
            }

            return;
        }

        var reason = UnreadWhy(server);
        var legacy = CrossProviderUrlWiring.BuildServerRuntimeEnvAssignments(
            server.Framework,
            website.Framework,
            PlaceholderWebsiteUrl,
            [],
            PlaceholderApiUrl,
            singleOriginCompose: website.SingleOriginCompose || server.SingleOriginCompose);
        foreach (var assignment in legacy)
        {
            if (ValueFor(EnvKeyClassifier.Classify(assignment.Key)) is { } value)
            {
                env.Add(assignment.Key, value, buildTime: false, secret: false, reason);
            }
        }
    }

    private static void BindDatabases(
        BindingSet env,
        AppServiceInput service,
        IReadOnlyList<AppServiceInput> all,
        DatastoreSpec? postgres,
        DatastoreSpec? redis)
    {
        // A worker or job with no scan of its own runs the server's code when it shares its unit, so it
        // reads the same settings.
        var source = service;
        if (service.Scan is null && !string.IsNullOrWhiteSpace(service.UnitPath))
        {
            source = all.FirstOrDefault(s => !ReferenceEquals(s, service)
                && s.Role == AppServiceRole.Server
                && s.Scan is not null
                && string.Equals(s.UnitPath, service.UnitPath, StringComparison.Ordinal)) ?? service;
        }

        var sharedWith = ReferenceEquals(source, service) ? null : source.Name;
        var scan = source.Scan;
        var conclusive = scan is { IsInconclusive: false };
        var candidates = new List<(string Key, string Why)>();

        if (conclusive)
        {
            foreach (var variable in scan!.Variables)
            {
                if (IsDatabaseClass(EnvKeyClassifier.Classify(variable.Name)))
                {
                    candidates.Add((variable.Name, DetectedWhy(variable, sharedWith)));
                }
            }
        }
        else
        {
            var reason = UnreadWhy(source);
            candidates.AddRange(UnreadDatabaseKeys.Select(key => (key, reason)));
        }

        // The service's own profile first, then the server's it shares a unit with: a worker's own keys
        // must not be dropped because it borrows the server's scan.
        var profiles = new List<(DatabaseRequirementProfile? Profile, string? From)> { (service.Database, null) };
        if (!ReferenceEquals(source, service))
        {
            profiles.Add((source.Database, sharedWith));
        }

        foreach (var (profile, from) in profiles)
        {
            foreach (var name in profile?.ConnectionStringKeys ?? [])
            {
                if (!string.IsNullOrWhiteSpace(name))
                {
                    candidates.Add(($"ConnectionStrings__{name.Trim()}",
                        $"The app reads the connection string \"{name.Trim()}\"" + (from is null ? "." : $" (shared with {from}).")));
                }
            }
        }

        if (conclusive && postgres is not null
            && !candidates.Any(c => EnvKeyClassifier.Classify(c.Key) is EnvKeyClass.DatabaseUri or EnvKeyClass.DotnetConnectionString))
        {
            candidates.Add(("DATABASE_URL", $"No database setting found in {FilesRead(scan!)}; DeployAt set DATABASE_URL, the common name."));
        }

        foreach (var (key, why) in candidates)
        {
            var datastore = EngineReading(key) switch
            {
                DatastoreEngine.Postgres => postgres,
                DatastoreEngine.Redis => redis,
                _ => null
            };
            var field = EnvKeyClassifier.Classify(key) switch
            {
                EnvKeyClass.DatabaseUri => ReferenceFields.DatabaseUrl,
                EnvKeyClass.RedisUri => ReferenceFields.RedisUrl,
                _ => ReferenceFields.ConnectionString
            };

            if (datastore is null)
            {
                // Worth saying only when the app was seen to read the key; the unread fallback names
                // keys for every engine on purpose.
                if (conclusive)
                {
                    env.Note(key, $"The app reads {key}, but this app has no database of that kind, so DeployAt set nothing for it.");
                }

                continue;
            }

            env.Add(key, Reference(datastore.Name, field), buildTime: false, secret: true, why);
        }
    }

    private static bool IsDatabaseClass(EnvKeyClass keyClass) => keyClass is EnvKeyClass.DatabaseUri
        or EnvKeyClass.DotnetConnectionString
        or EnvKeyClass.RedisConnectionString
        or EnvKeyClass.RedisUri;

    /// <summary>The engine a key of this class is bound to; null for any other key. The one mapping the builder and the writer's "not provisioned yet" line share.</summary>
    internal static DatastoreEngine? EngineReading(string key) => EnvKeyClassifier.Classify(key) switch
    {
        EnvKeyClass.DatabaseUri or EnvKeyClass.DotnetConnectionString => DatastoreEngine.Postgres,
        EnvKeyClass.RedisConnectionString or EnvKeyClass.RedisUri => DatastoreEngine.Redis,
        _ => null
    };

    private static string Reference(string name, string field) => "${{" + name + "." + field + "}}";

    private static string UnreadWhy(AppServiceInput service)
    {
        var whose = service.Role switch
        {
            AppServiceRole.Website => "the website's",
            AppServiceRole.Server => "the server's",
            _ => $"{service.Name}'s"
        };
        return $"DeployAt could not read {whose} configuration, so DeployAt used the usual names.";
    }

    private static string DetectedWhy(DetectedEnvVar variable, string? sharedWith)
    {
        var files = variable.SeenIn.Count == 0
            ? "the repository"
            : JoinWords(variable.SeenIn.Select(SourceFile).Distinct(StringComparer.Ordinal));
        return $"Detected in {files}" + (sharedWith is null ? "." : $" (shared with {sharedWith}).");
    }

    private static string FilesRead(AppServiceScan scan) =>
        scan.FilesRead.Count == 0
            ? "the files DeployAt read"
            : JoinWords(scan.FilesRead.Select(SourceFile).Distinct(StringComparer.Ordinal));

    /// <summary>The file an <c>EnvVarDetector</c> source label stands for, in words a user knows.</summary>
    private static string SourceFile(string source) => source.ToLowerInvariant() switch
    {
        "appsettings" => "appsettings.json",
        "dotenv" => ".env.example",
        "compose" => "docker-compose.yml",
        "dockerfile" => "the Dockerfile",
        "readme" => "the README",
        "workflows" => "the GitHub workflows",
        _ => source
    };

    private static string JoinWords(IEnumerable<string> items)
    {
        var list = items.ToList();
        return list.Count <= 1 ? string.Concat(list) : string.Join(", ", list[..^1]) + " and " + list[^1];
    }

    private static string Describe(IReadOnlyList<AppServiceInput> services, string what) => services.Count switch
    {
        0 => $"no {what}",
        1 => $"one {what} ({services[0].Name})",
        _ => $"{services.Count} {what}s ({string.Join(", ", services.Select(s => s.Name))})"
    };

    /// <summary>One service's bindings: the first writer of a key wins, and a key the user set is never bound.</summary>
    private sealed class BindingSet(AppServiceInput service, IReadOnlySet<string> userSet, List<BindingNote> notes)
    {
        private readonly List<EnvBinding> bindings = [];
        private readonly HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        public IReadOnlyList<EnvBinding> Bindings => bindings;

        public void Note(string? key, string why) => notes.Add(new BindingNote(service.Name, key, why));

        public void Add(string key, string value, bool buildTime, bool secret, string why)
        {
            if (!seen.Add(key))
            {
                return;
            }

            if (IsUserSet(key))
            {
                Note(key, $"You set {key} yourself; DeployAt leaves it.");
                return;
            }

            // A static site has no runtime: anything it reads, it reads while it is built.
            buildTime |= service.Kind == ServiceKind.Static;
            bindings.Add(new EnvBinding(key, ValueSource.Reference, value, buildTime, secret, why));
            Note(key, why);
        }

        private bool IsUserSet(string key)
        {
            if (userSet.Contains(key))
            {
                return true;
            }

            // Whoever sets any element of an origins array owns the whole array.
            return EnvKeyClassifier.TryGetIndexedPrefix(key, out var prefix)
                && userSet.Any(k => EnvKeyClassifier.TryGetIndexedPrefix(k, out var other)
                    && string.Equals(prefix, other, StringComparison.OrdinalIgnoreCase));
        }
    }
}

