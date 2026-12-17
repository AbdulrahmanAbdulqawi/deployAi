using DeployAI.Core.AppSpec;
using DeployAI.Core.Deployments;
using DeployAI.Core.Deployments.Graph;
using DeployAI.Core.Deployments.Graph.Transforms;
using DeployAI.Infrastructure.GitHub;

namespace DeployAI.Api.Services.AppModel;

/// <summary>What part a service plays in the app, as detection or the user declared it.</summary>
public enum AppServiceRole
{
    Website,
    Server,
    Declared,

    /// <summary>
    /// One compose resource standing for the whole app (plan item 3.47). Its settings reach a container only
    /// through the compose file, so only keys the file passes are bound.
    /// </summary>
    Compose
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
    string? StartCommand = null,
    string? ComposeFile = null);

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

        // A website that runs as a server (Next.js API routes, Nuxt server routes) is the app's server when
        // nothing else is, so it reads the databases a server would (DatastoreOwner's rule). The Next.js test
        // app's DATABASE_URL would otherwise never have been bound (2026-12-15).
        var siteOwner = inputs.Services.Any(s => s.Role is AppServiceRole.Server or AppServiceRole.Compose)
            ? null
            : websites.FirstOrDefault(s => s.Kind != ServiceKind.Static);

        var services = new List<ServiceSpec>();
        foreach (var service in inputs.Services)
        {
            var env = new BindingSet(service, userSet, notes);

            if (service.Role == AppServiceRole.Compose)
            {
                BindCompose(env, service, inputs.Services, inputs.Datastores);
            }
            else if (website is not null && server is not null)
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

            if ((service.Role is not (AppServiceRole.Website or AppServiceRole.Compose) || ReferenceEquals(service, siteOwner))
                && service.Kind != ServiceKind.Static)
            {
                BindDatabases(env, service, inputs.Services, inputs.Datastores);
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

    private const string SharedAddressNote = "The website and its API share one address, so the website needs no API address.";

    /// <summary>The compose file's name when the writer did not say, and the detector's label for it.</summary>
    private const string DefaultComposeFile = "docker-compose.yml";
    private const string ComposeSource = "compose";

    /// <summary>
    /// A compose app's bindings (plan item 3.47): only keys its compose file passes to a container, because on
    /// Coolify's compose build pack a variable set on the resource reaches a container only through
    /// <c>${VAR}</c> in that file. The legacy wiring wrote <see cref="CrossProviderUrlWiring.ResolveApiEnvKeys"/>'
    /// guessed names onto the resource, and every one the file never mentioned did nothing, silently. Neither
    /// guessed list is consulted here, and there is no framework-convention fallback: a key the code reads and
    /// the file does not pass is named in a note instead.
    /// </summary>
    private static void BindCompose(
        BindingSet env,
        AppServiceInput compose,
        IReadOnlyList<AppServiceInput> all,
        IReadOnlyList<DatastoreSpec> datastores)
    {
        var file = string.IsNullOrWhiteSpace(compose.ComposeFile) ? DefaultComposeFile : compose.ComposeFile.Trim();
        var scan = compose.Scan;
        if (scan is not { IsInconclusive: false } || !scan.FilesRead.Contains(ComposeSource, StringComparer.OrdinalIgnoreCase))
        {
            // "Could not look", never "passes nothing": the writer keeps the previous wiring on this answer.
            env.Note(null, $"DeployAt could not read {file}, so it set nothing on this app from references.");
            return;
        }

        static bool Passed(DetectedEnvVar variable) =>
            variable.SeenIn.Contains(ComposeSource, StringComparer.OrdinalIgnoreCase);

        foreach (var variable in scan.Variables.Where(v => !Passed(v) && IsWiredClass(EnvKeyClassifier.Classify(v.Name))))
        {
            env.Note(variable.Name,
                $"{variable.Name} is read by the code but {file} does not pass it to any service, so setting it would have no effect.");
        }

        if (scan.FilesRead.All(f => string.Equals(f, ComposeSource, StringComparison.OrdinalIgnoreCase)))
        {
            // Without it the list of keys the file fails to pass would be empty for want of looking.
            env.Note(null, $"DeployAt found none of the code's own configuration files (.env.example, appsettings.json), "
                + $"so it cannot say whether the code reads a setting {file} does not pass.");
        }

        var passed = scan.Variables.Where(Passed).ToList();

        // 1. The website's API base: the proxy path the one address serves its API under, needed while it builds.
        var apiKeys = passed.Where(v => EnvKeyClassifier.Classify(v.Name) == EnvKeyClass.WebsiteApiUrl).ToList();
        if (CrossProviderUrlWiring.UsesRelativeApiPaths(compose.Framework) || apiKeys.Count == 0)
        {
            env.Note(null, SharedAddressNote);
        }
        else
        {
            foreach (var variable in apiKeys)
            {
                env.Add(variable.Name, SingleOriginTransform.DefaultPathPrefix, buildTime: true, secret: false,
                    DetectedWhy(variable, sharedWith: null), ValueSource.Literal);
            }
        }

        // 2. Origins and the frontend's URL: the app's own address, since both halves sit behind it.
        foreach (var variable in passed)
        {
            var keyClass = EnvKeyClassifier.Classify(variable.Name);
            var value = keyClass switch
            {
                EnvKeyClass.OriginList or EnvKeyClass.OriginIndexed => Reference(compose.Name, ReferenceFields.PublicOrigins),
                EnvKeyClass.SingleFrontendUrl => Reference(compose.Name, ReferenceFields.PublicUrl),
                _ => null
            };
            if (value is null)
            {
                continue;
            }

            var key = keyClass == EnvKeyClass.OriginIndexed && EnvKeyClassifier.TryGetIndexedPrefix(variable.Name, out var prefix)
                ? $"{prefix}__0"
                : variable.Name;
            env.Add(key, value, buildTime: false, secret: false, DetectedWhy(variable, sharedWith: null));
        }

        // 3. Databases, from the passed keys only: a common name the file does not pass would reach no container.
        BindDatabases(env, compose with { Scan = scan with { Variables = passed } }, all, datastores, commonNameFallback: false);
    }

    /// <summary>The key classes a compose app has bound for it; a key of another class is the app's own business.</summary>
    private static bool IsWiredClass(EnvKeyClass keyClass) => keyClass is EnvKeyClass.WebsiteApiUrl
        or EnvKeyClass.OriginList
        or EnvKeyClass.OriginIndexed
        or EnvKeyClass.SingleFrontendUrl
        || IsDatabaseClass(keyClass);

    private static void BindWebsiteApiUrl(BindingSet env, AppServiceInput website, AppServiceInput server)
    {
        if (website.SingleOriginCompose || server.SingleOriginCompose)
        {
            env.Note(null, SharedAddressNote);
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
        IReadOnlyList<DatastoreSpec> datastores,
        bool commonNameFallback = true)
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
            var reason = UnreadDatabaseWhy(source);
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

        // Postgres only: whether a MySQL- or Mongo-only app wants a DATABASE_URL it never named is not
        // something the scan can answer, so the common-name fallback stays where it always was.
        if (commonNameFallback && conclusive && datastores.Any(d => d.Engine == DatastoreEngine.Postgres)
            && !candidates.Any(c => EnvKeyClassifier.Classify(c.Key) is EnvKeyClass.DatabaseUri or EnvKeyClass.DotnetConnectionString))
        {
            // Owner decision D-E: an app whose scan names only Redis was handed DATABASE_URL for whatever
            // Postgres the project had (the wizard provisions one by default), a secret nothing in it reads,
            // presented in the deploy log as if it were a reason. Redis-only means the scan read keys, every
            // one is Redis, and detection found no Postgres requirement either; anything less keeps the
            // fallback, because "read no key" is not "reads only Redis".
            var redisOnly = candidates.Count > 0
                && candidates.All(c => EnvKeyClassifier.Classify(c.Key) is EnvKeyClass.RedisConnectionString or EnvKeyClass.RedisUri)
                && profiles.All(p => p.Profile is not { RequiresPostgres: true });
            if (redisOnly)
            {
                env.Note(null, $"The app reads only Redis ({JoinWords(candidates.Select(c => c.Key).Distinct(StringComparer.OrdinalIgnoreCase))}) "
                    + $"in {FilesRead(scan!)}, so DeployAt did not add DATABASE_URL: nothing in it reads that setting.");
            }
            else
            {
                candidates.Add(("DATABASE_URL", $"No database setting found in {FilesRead(scan!)}; DeployAt set DATABASE_URL, the common name."));
            }
        }

        // The unread fallback names DATABASE_URL, ConnectionStrings__Default and POSTGRES_URL at once; aimed
        // at a lone MySQL or MongoDB, all three would carry its address under names the app may never read.
        // An unread service keeps the Postgres and Redis it always got; only a key seen read reaches the rest.
        var pool = conclusive
            ? datastores
            : datastores.Where(d => d.Engine is DatastoreEngine.Postgres or DatastoreEngine.Redis).ToList();

        foreach (var (key, why) in candidates)
        {
            var reading = Read(key, pool);
            if (reading.Datastore is not { } datastore)
            {
                // Worth saying only when the app was seen to read the key; the unread fallback names
                // keys for every engine on purpose.
                if (conclusive)
                {
                    env.Note(key, reading.Ambiguous is { } ambiguous
                        ? $"The app reads {key}, and this app has {ambiguous.Count} {ambiguous.Engine} databases; DeployAt did not guess which one it means."
                        : $"The app reads {key}, but this app has no database of that kind, so DeployAt set nothing for it.");
                }

                continue;
            }

            env.Add(key, Reference(datastore.Name, Field(EnvKeyClassifier.Classify(key), datastore.Engine)), buildTime: false, secret: true, why);
        }
    }

    private static bool IsDatabaseClass(EnvKeyClass keyClass) => keyClass is EnvKeyClass.DatabaseUri
        or EnvKeyClass.DotnetConnectionString
        or EnvKeyClass.RedisConnectionString
        or EnvKeyClass.RedisUri
        or EnvKeyClass.MongoUri
        or EnvKeyClass.MySqlUri;

    /// <summary>
    /// The datastore a key of this class is bound to among <paramref name="datastores"/>; null for any other
    /// key, when none of its kind exists, or when two could answer it. The one mapping the builder and the
    /// writer's "not provisioned yet" line share.
    /// </summary>
    internal static DatastoreSpec? EngineReading(string key, IReadOnlyList<DatastoreSpec> datastores) =>
        Read(key, datastores).Datastore;

    private readonly record struct Reading(DatastoreSpec? Datastore, (int Count, string Engine)? Ambiguous);

    // Plan item 3.38: only the first Postgres and the first Redis were ever bound, so a provisioned MySQL
    // or MongoDB existed and never reached the app that read it. A generic SQL key (DATABASE_URL,
    // ConnectionStrings__X) still means Postgres whenever there is one; otherwise it goes to the only other
    // database there is, and to none when two could answer it, because a guess binds the wrong data.
    private static Reading Read(string key, IReadOnlyList<DatastoreSpec> datastores)
    {
        var postgres = datastores.Where(d => d.Engine == DatastoreEngine.Postgres).ToList();
        var mySql = datastores.Where(d => d.Engine is DatastoreEngine.MySql or DatastoreEngine.MariaDb).ToList();
        var mongo = datastores.Where(d => d.Engine == DatastoreEngine.MongoDb).ToList();

        switch (EnvKeyClassifier.Classify(key))
        {
            case EnvKeyClass.RedisConnectionString or EnvKeyClass.RedisUri:
                return new Reading(datastores.FirstOrDefault(d => d.Engine == DatastoreEngine.Redis), null);
            case EnvKeyClass.MongoUri:
                return Only(mongo, "MongoDB");
            case EnvKeyClass.MySqlUri:
                return Only(mySql, MySqlLabel(mySql));
            case EnvKeyClass.DatabaseUri or EnvKeyClass.DotnetConnectionString:
                if (postgres.Count > 0)
                {
                    return new Reading(postgres[0], null);
                }

                // A key that names Postgres (POSTGRES_URL, ConnectionStrings__Postgres) is never another engine's.
                if (key.Contains("postgres", StringComparison.OrdinalIgnoreCase))
                {
                    return new Reading(null, null);
                }

                if (mySql.Count > 0 && mongo.Count == 0)
                {
                    return Only(mySql, MySqlLabel(mySql));
                }

                if (mongo.Count > 0 && mySql.Count == 0)
                {
                    return Only(mongo, "MongoDB");
                }

                return mySql.Count + mongo.Count > 0
                    ? new Reading(null, (mySql.Count + mongo.Count, "MySQL, MariaDB or MongoDB"))
                    : new Reading(null, null);
            default:
                return new Reading(null, null);
        }

        static Reading Only(List<DatastoreSpec> candidates, string engine) => candidates.Count switch
        {
            0 => new Reading(null, null),
            1 => new Reading(candidates[0], null),
            _ => new Reading(null, (candidates.Count, engine))
        };

        static string MySqlLabel(List<DatastoreSpec> candidates) =>
            candidates.All(d => d.Engine == DatastoreEngine.MySql) ? "MySQL"
            : candidates.All(d => d.Engine == DatastoreEngine.MariaDb) ? "MariaDB"
            : "MySQL or MariaDB";
    }

    /// <summary>
    /// The field a key of this class reads. The Mongo driver takes a URI even under
    /// <c>ConnectionStrings__X</c>, so a MongoDB binding is always its URL; a .NET connection string for a
    /// SQL engine gets the driver's keyword form.
    /// </summary>
    private static string Field(EnvKeyClass keyClass, DatastoreEngine engine) => (keyClass, engine) switch
    {
        (_, DatastoreEngine.MongoDb) => ReferenceFields.DatabaseUrl,
        (EnvKeyClass.RedisUri, _) => ReferenceFields.RedisUrl,
        (EnvKeyClass.DatabaseUri or EnvKeyClass.MySqlUri, _) => ReferenceFields.DatabaseUrl,
        _ => ReferenceFields.ConnectionString
    };

    private static string Reference(string name, string field) => "${{" + name + "." + field + "}}";

    private static string UnreadWhy(AppServiceInput service) =>
        $"DeployAt could not read {Whose(service)} configuration, so DeployAt used the usual names.";

    /// <summary>
    /// Why an unread service got <see cref="UnreadDatabaseKeys"/> (owner decision D-E). "Could not look" in
    /// so many words: the same keys on a Redis-only app that was read would be a wrong answer, here they
    /// are the only answer available, and the deploy log has to say which of the two it is.
    /// </summary>
    private static string UnreadDatabaseWhy(AppServiceInput service) =>
        $"DeployAt could not read {Whose(service)} configuration, so it could not look at which databases the app uses; "
        + $"DeployAt set the usual database names ({JoinWords(UnreadDatabaseKeys)}) for the databases this app has, "
        + "even though the app may read only Redis.";

    private static string Whose(AppServiceInput service) => service.Role switch
    {
        AppServiceRole.Website => "the website's",
        AppServiceRole.Server => "the server's",
        _ => $"{service.Name}'s"
    };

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

        public void Add(string key, string value, bool buildTime, bool secret, string why, ValueSource source = ValueSource.Reference)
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
            bindings.Add(new EnvBinding(key, source, value, buildTime, secret, why));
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

