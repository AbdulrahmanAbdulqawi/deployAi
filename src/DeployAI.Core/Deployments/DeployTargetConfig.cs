using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace DeployAI.Core.Deployments;

/// <summary>
/// The parsed shape of a <c>DeployTarget.ConfigJson</c> blob - build/start commands, framework,
/// role ("website"/"server"/"database"), and Railway-specific database linkage. Every layer that
/// reads or writes a deploy target's config goes through <see cref="Parse"/>/<see cref="ToJson"/>
/// rather than touching the raw JSON string directly.
/// </summary>
public sealed class DeployTargetConfig
{
    [JsonPropertyName("rootDirectory")]
    public string? RootDirectory { get; set; }

    /// <summary>"website", "server", or "database" - see <see cref="IsDatabaseTarget"/>/<see cref="IsDeployableTarget"/>.</summary>
    [JsonPropertyName("role")]
    public string? Role { get; set; }

    [JsonPropertyName("outputDirectory")]
    public string? OutputDirectory { get; set; }

    [JsonPropertyName("buildCommand")]
    public string? BuildCommand { get; set; }

    [JsonPropertyName("installCommand")]
    public string? InstallCommand { get; set; }

    [JsonPropertyName("framework")]
    public string? Framework { get; set; }

    [JsonPropertyName("startCommand")]
    public string? StartCommand { get; set; }

    [JsonPropertyName("dockerfilePath")]
    public string? DockerfilePath { get; set; }

    /// <summary>
    /// The port the generated image listens on, recorded when DeployAI selects the Dockerfile build
    /// so a later config sync re-sends it rather than inferring one from the framework name.
    /// </summary>
    public string? ExposedPort { get; set; }

    /// <summary>
    /// The value DeployAt last wrote into the app's <c>PORT</c> (and, for .NET,
    /// <c>ASPNETCORE_HTTP_PORTS</c>) setting, so a later deploy can tell its own write from the user's.
    /// Null when DeployAt has written neither.
    /// </summary>
    /// <remarks>
    /// Without it every deploy after the first read DeployAt's own <c>PORT</c> as the user's and left
    /// it alone, so when the routed port moved -- a Dockerfile <c>EXPOSE</c> read per deploy, a port
    /// changed in Settings -- the app kept listening on the old one, behind a 502, and the deploy log
    /// blamed a setting nobody but DeployAt had written (plan item 2.6 review).
    /// </remarks>
    [JsonPropertyName("managedPort")]
    public string? ManagedPort { get; set; }

    /// <summary>
    /// The release command DeployAt last set as the Railway service's <c>preDeployCommand</c>, so a
    /// later deploy can take back its own command when the repository stops declaring one. Null when
    /// DeployAt has set none.
    /// </summary>
    /// <remarks>
    /// Without the record there are two wrong answers: never clear, and a migrate step removed from
    /// the repository keeps running before every deploy; always clear, and a command the user set in
    /// Railway's dashboard is wiped by the next deploy. A command DeployAt never wrote is the user's
    /// and is never touched (plan item 2.12).
    /// </remarks>
    [JsonPropertyName("managedPreDeployCommand")]
    public string? ManagedPreDeployCommand { get; set; }

    [JsonPropertyName("serviceDirectory")]
    public string? ServiceDirectory { get; set; }

    /// <summary>
    /// Where DeployAt's Dockerfile build runs — Coolify's base directory — when a provisioner chose
    /// it, rooted with a leading slash (<c>/</c> is the repository root). Null when nothing was
    /// decided, in which case the build runs from <see cref="RootDirectory"/>.
    /// </summary>
    /// <remarks>
    /// Its own field rather than a rewrite of <see cref="RootDirectory"/> (doc 14, DD-3): the root is
    /// what the user chose and what env wiring, scans and the settings page read, while this is what
    /// one build needs. Without it the decision lived only on Coolify. The SSR provisioner found a
    /// Next.js app at <c>apps/web</c> under a target configured at <c>apps</c> and set the base
    /// directory to <c>/apps/web</c>; the config sync a few lines later in the same deploy re-derived
    /// it from the stored root and sent <c>/apps</c>, where there is no Dockerfile.
    /// </remarks>
    [JsonPropertyName("buildContextDirectory")]
    public string? BuildContextDirectory { get; set; }

    /// <summary>
    /// The app root of the detected unit this target deploys, in detection's path form
    /// (<c>Detection.RepositoryPath</c>): <c>""</c> is the repository root, <c>null</c> means the
    /// target has not been bound yet.
    /// </summary>
    /// <remarks>
    /// Where an app lives had two or three independent answers, re-derived at deploy time by each
    /// reader and never persisted (<c>docs/research/deployat-current-detection.md</c> §3), so the
    /// orchestrator, the SSR provisioner and the config sync could each settle on a different
    /// directory within one deploy. Binding is recorded once and read by all of them. It is cleared
    /// when the user moves the target, like <see cref="BuildContextDirectory"/>, and rebound on the
    /// next deploy.
    /// </remarks>
    [JsonPropertyName("detectionUnitPath")]
    public string? DetectionUnitPath { get; set; }

    /// <summary>
    /// The compose file this target deploys, set only when the whole app is one Docker Compose
    /// resource rather than one application per role.
    /// </summary>
    /// <remarks>
    /// A single-origin compose plan has a website part and a server part, but they become one
    /// Coolify application — so only one deploy target is created, and it is given the website's
    /// role because that is the half facing the browser. Nothing used to record that the target
    /// was a compose deployment at all, and every later reader re-derived the shape from a lone
    /// website target: readiness could not tell it needed a compose file, and the SSR provisioner
    /// switched the application off compose onto a Dockerfile build of the client alone. The plan
    /// was right, the persistence was lossy, and the last writer guessed.
    /// </remarks>
    [JsonPropertyName("composeFileLocation")]
    public string? ComposeFileLocation { get; set; }

    /// <summary>The compose service the domain attaches to; the rest stay on the internal network.</summary>
    [JsonPropertyName("domainServiceName")]
    public string? DomainServiceName { get; set; }

    /// <summary>
    /// The domain the user asked this target to be reachable at, without a scheme.
    /// </summary>
    /// <remarks>
    /// The service name above was persisted and the domain itself was not, which made the pair
    /// useless: a compose app cannot be given a domain at creation — Coolify rejects
    /// docker_compose_domains before the first deploy parses the compose file — so the only chance
    /// to use it comes later, from the post-deploy hook, by which point the typed value was gone.
    /// The wizard offers the field only on compose plans, so the one place the product asked for a
    /// domain was the one place it could not keep it, and the app silently fell back to sslip.io.
    /// </remarks>
    [JsonPropertyName("customDomain")]
    public string? CustomDomain { get; set; }

    /// <summary>
    /// Where the server's own source lives — Program.cs, Controllers, appsettings.json — carried on
    /// the website-role target because the compose plan's server part never becomes a target of its
    /// own.
    /// </summary>
    /// <remarks>
    /// Not necessarily where the server's Dockerfile is: <see cref="ComposeServerRootDirectory"/>
    /// answers that. A root-context multi-stage build — Mirqab's shape — COPYs the whole repository
    /// and publishes a nested project, so the build runs from the repository root while the source
    /// this field points at sits three directories down. The two were stored as one value until a
    /// database-provisioning fix made source-directory detection correct, which immediately turned
    /// every reader that (reasonably, at the time) treated this as "the server's directory" into a
    /// reader of the wrong one for the Dockerfile-path question specifically.
    /// </remarks>
    [JsonPropertyName("composeServerDirectory")]
    public string? ComposeServerDirectory { get; set; }

    /// <summary>
    /// Where the server's Docker build actually runs from — what compose's own <c>build:</c>
    /// context points at, and where its Dockerfile has to sit. Null falls back to
    /// <see cref="ComposeServerDirectory"/>, which is correct whenever a build's context is its own
    /// project directory and only wrong for the root-context-with-a-nested-project shape this field
    /// exists to record separately.
    /// </summary>
    [JsonPropertyName("composeServerRootDirectory")]
    public string? ComposeServerRootDirectory { get; set; }

    /// <summary>The server half's framework, carried for the same reason as <see cref="ComposeServerDirectory"/>.</summary>
    [JsonPropertyName("composeServerFramework")]
    public string? ComposeServerFramework { get; set; }

    /// <summary>
    /// Whether this target is one Docker Compose resource hosting several services, rather than a
    /// single application built from a build pack.
    /// </summary>
    [JsonIgnore]
    public bool IsComposeTarget => !string.IsNullOrWhiteSpace(ComposeFileLocation);

    /// <summary>Whether a Docker build should use the repo root as build context even though <see cref="RootDirectory"/> points at a subfolder.</summary>
    [JsonPropertyName("dockerUsesRepositoryRoot")]
    public bool DockerUsesRepositoryRoot { get; set; }

    /// <summary>"postgres" or "redis", set only on database-role targets.</summary>
    [JsonPropertyName("databaseEngine")]
    public string? DatabaseEngine { get; set; }

    /// <summary>The Railway project a linked database service lives in, set only on database-role targets.</summary>
    [JsonPropertyName("railwayProjectId")]
    public string? RailwayProjectId { get; set; }

    /// <summary>The Railway service name a database-role target's connection info was linked from.</summary>
    [JsonPropertyName("linkedServiceName")]
    public string? LinkedServiceName { get; set; }

    [JsonPropertyName("includePostgres")]
    public bool IncludePostgres { get; set; }

    [JsonPropertyName("includeRedis")]
    public bool IncludeRedis { get; set; }

    /// <summary>
    /// Keys stored in the target's config that this type does not model, carried through
    /// <see cref="Parse"/>, <see cref="ToJson"/> and <see cref="MergeUpdate"/> unchanged. Never
    /// passed to a provider: <see cref="ToEnvironmentEntries"/> reads modelled fields only.
    /// </summary>
    /// <remarks>
    /// The wizard records the branch a Coolify application was created on (<c>coolifyGitBranch</c>)
    /// and its build pack (<c>coolifyBuildPack</c>), and the settings page and workspace read the
    /// branch back to warn when a deploy targets a different one. Neither key was a field here, so
    /// the first save that went through this type — a config sync, a recorded Dockerfile build, a
    /// settings update — silently erased them, and the branch-mismatch warning could never fire
    /// again for that app. A persisted answer this type does not understand is still an answer.
    /// </remarks>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? AdditionalProperties { get; set; }

    /// <summary>Whether this target represents a database (Postgres/Redis) rather than a deployable app.</summary>
    public bool IsDatabaseTarget =>
        string.Equals(Role, DeploymentPartRoles.Database, StringComparison.OrdinalIgnoreCase);

    public bool IsStorageTarget =>
        string.Equals(Role, DeploymentPartRoles.Storage, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Databases and buckets are provisioned, not deployed — nothing is built or published for
    /// them, so they must stay out of deploy loops and progress bars.
    /// </summary>
    public bool IsDeployableTarget => !IsDatabaseTarget && !IsStorageTarget;

    /// <summary>Parses a target's ConfigJson, returning an empty config (not throwing) for null/empty/invalid JSON.</summary>
    public static DeployTargetConfig Parse(string? configJson)
    {
        if (string.IsNullOrWhiteSpace(configJson) || configJson == "{}")
        {
            return new DeployTargetConfig();
        }

        try
        {
            return JsonSerializer.Deserialize<DeployTargetConfig>(configJson) ?? new DeployTargetConfig();
        }
        catch (JsonException)
        {
            return new DeployTargetConfig();
        }
    }

    /// <summary>
    /// Records a Dockerfile build a provisioner arranged — where it runs, which Dockerfile, and the
    /// port the image listens on — so the config sync before the deploy sends exactly that.
    /// </summary>
    /// <param name="baseDirectory">The build directory, relative to the repository root; empty for the root.</param>
    /// <param name="dockerfileLocation">The Dockerfile, relative to <paramref name="baseDirectory"/>.</param>
    /// <param name="exposedPort">The port the image listens on.</param>
    public void RecordDockerfileBuild(string baseDirectory, string dockerfileLocation, int exposedPort)
    {
        BuildContextDirectory = "/" + baseDirectory.Trim().Replace('\\', '/').Trim('/');
        DockerfilePath = dockerfileLocation;
        ExposedPort = exposedPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Serializes this config back to the JSON stored in <c>DeployTarget.ConfigJson</c>.</summary>
    public string ToJson() => JsonSerializer.Serialize(this);

    /// <summary>
    /// Applies a partial update to this config and returns the result, leaving this instance as it
    /// was. A key present in <paramref name="updateJson"/> overwrites the stored value; a key the
    /// update does not mention keeps the stored value; a key sent as <c>null</c> or as an empty or
    /// whitespace string clears that field (a cleared flag becomes <c>false</c>). <see cref="Role"/>
    /// is never changed by an update — a target is created with its role and keeps it. Keys match
    /// property names case-insensitively. A stored key this type does not model (see
    /// <see cref="AdditionalProperties"/>) is kept, overwritten or cleared like a field; a key that is
    /// neither a config field nor already stored is ignored.
    /// </summary>
    /// <remarks>
    /// The settings page used to send a config rebuilt from the handful of fields it shows, and the
    /// endpoint stored it wholesale. Everything the page did not know about — the compose file,
    /// the compose server's directories, the custom domain, the exposed port — was erased by one
    /// click of Save, and a compose app came back as a plain website deploying its client alone.
    /// </remarks>
    /// <exception cref="Exceptions.DeployAIException">
    /// The update is not a JSON object, or gives a field a value of the wrong type.
    /// </exception>
    public DeployTargetConfig MergeUpdate(string? updateJson)
    {
        var stored = JsonSerializer.SerializeToNode(this)!.AsObject();
        if (string.IsNullOrWhiteSpace(updateJson))
        {
            return Deserialize(stored);
        }

        JsonObject update;
        try
        {
            update = JsonNode.Parse(updateJson) as JsonObject
                ?? throw new Exceptions.DeployAIException(
                    "invalid_target_config", "A target's settings must be sent as a JSON object.");
        }
        catch (JsonException)
        {
            throw new Exceptions.DeployAIException(
                "invalid_target_config", "A target's settings could not be read.");
        }

        // The stored node holds every serialized property, so its keys are the canonical names;
        // matching through them lets "exposedPort" reach ExposedPort, which has no camelCase name.
        // Unmodelled stored keys are written after the modelled ones, so where the two differ only
        // in case (an old "exposedPort" kept beside "ExposedPort") the field wins, and the collision
        // does not throw.
        var canonicalKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, _) in stored)
        {
            canonicalKeys.TryAdd(key, key);
        }

        foreach (var (key, value) in update)
        {
            if (!canonicalKeys.TryGetValue(key, out var canonical) ||
                string.Equals(canonical, "role", StringComparison.Ordinal))
            {
                continue;
            }

            if (value is null ||
                (value.GetValueKind() == JsonValueKind.String && string.IsNullOrWhiteSpace(value.GetValue<string>())))
            {
                stored.Remove(canonical);
                continue;
            }

            stored[canonical] = value.DeepClone();
        }

        // The build context was chosen for the app where it was. A user who moves the target has
        // made a newer decision, and a kept build context would outrank it on the next config sync;
        // the provisioner chooses again from the new place on the next deploy. The same holds when
        // the user names a different Dockerfile: a build context is what marks the Dockerfile record
        // as DeployAt's, and kept, the next deploy would write "/Dockerfile" back over their path.
        if (!update.Any(kvp => string.Equals(kvp.Key, "buildContextDirectory", StringComparison.OrdinalIgnoreCase)) &&
            (MovedBy(update, "rootDirectory", RootDirectory) ||
             MovedBy(update, "serviceDirectory", ServiceDirectory) ||
             MovedBy(update, "dockerfilePath", DockerfilePath)))
        {
            stored.Remove("buildContextDirectory");
        }

        // The detected unit was bound for the app where it was, and it outranks the root when the next
        // deploy binds again; kept after a move, it would keep the old unit's build and run settings
        // under the user's new choice. A different Dockerfile does not move the app, so it keeps it.
        if (!update.Any(kvp => string.Equals(kvp.Key, "detectionUnitPath", StringComparison.OrdinalIgnoreCase)) &&
            (MovedBy(update, "rootDirectory", RootDirectory) ||
             MovedBy(update, "serviceDirectory", ServiceDirectory)))
        {
            stored.Remove("detectionUnitPath");
        }

        return Deserialize(stored);
    }

    private static bool MovedBy(JsonObject update, string key, string? current)
    {
        var sent = update.FirstOrDefault(kvp => string.Equals(kvp.Key, key, StringComparison.OrdinalIgnoreCase));
        if (sent.Key is null)
        {
            return false;
        }

        var value = sent.Value?.GetValueKind() == JsonValueKind.String ? sent.Value.GetValue<string>() : null;
        return !string.Equals(Normalize(value), Normalize(current), StringComparison.OrdinalIgnoreCase);

        static string Normalize(string? path) => (path ?? string.Empty).Trim().Replace('\\', '/').Trim('/');
    }

    private static DeployTargetConfig Deserialize(JsonObject node)
    {
        try
        {
            return node.Deserialize<DeployTargetConfig>() ?? new DeployTargetConfig();
        }
        catch (JsonException)
        {
            throw new Exceptions.DeployAIException(
                "invalid_target_config", "One of the target's settings has a value of the wrong type.");
        }
    }

    /// <summary>Builds a database-role config linking to a provisioned Railway database service.</summary>
    public static DeployTargetConfig FromDatabaseService(
        string databaseEngine,
        string railwayProjectId,
        string linkedServiceName) =>
        new()
        {
            Role = "database",
            DatabaseEngine = databaseEngine,
            RailwayProjectId = railwayProjectId,
            LinkedServiceName = linkedServiceName
        };

    /// <summary>Builds a config from a detected frontend build profile (used for website-role targets).</summary>
    public static DeployTargetConfig FromProfile(FrontendBuildProfile profile, string role) =>
        new()
        {
            RootDirectory = profile.RootDirectory,
            Role = role,
            OutputDirectory = profile.OutputDirectory,
            BuildCommand = profile.BuildCommand,
            InstallCommand = profile.InstallCommand,
            Framework = profile.Framework
        };

    /// <summary>Builds a config from a detected backend build profile (used for server-role targets).</summary>
    public static DeployTargetConfig FromServerProfile(ServerBuildProfile profile, string role) =>
        new()
        {
            RootDirectory = profile.RootDirectory,
            Role = role,
            BuildCommand = profile.BuildCommand,
            InstallCommand = profile.InstallCommand,
            StartCommand = profile.StartCommand,
            Framework = profile.Framework,
            DockerfilePath = profile.DockerfilePath,
            ServiceDirectory = profile.ServiceDirectory ?? profile.RootDirectory,
            DockerUsesRepositoryRoot = profile.DockerUsesRepositoryRoot
        };

    /// <summary>Flattens the non-empty build-relevant fields into a string dictionary, for passing as deploy-time environment entries.</summary>
    public IReadOnlyDictionary<string, string> ToEnvironmentEntries()
    {
        var entries = new Dictionary<string, string>();
        AddEntry(entries, "dockerfilePath", DockerfilePath?.Trim().Trim('/'));
        AddEntry(entries, "exposedPort", ExposedPort?.Trim());
        AddEntry(entries, "serviceDirectory", ServiceDirectory?.Trim().Trim('/'));
        if (DockerUsesRepositoryRoot)
        {
            entries["dockerUsesRepositoryRoot"] = "true";
        }

        AddEntry(entries, "rootDirectory", RootDirectory?.Trim().Trim('/'));
        if (!entries.ContainsKey("rootDirectory") && !string.IsNullOrWhiteSpace(DockerfilePath))
        {
            entries["rootDirectory"] = ".";
        }

        AddEntry(entries, "outputDirectory", OutputDirectory?.Trim().Trim('/'));
        AddEntry(entries, "buildCommand", BuildCommand);
        AddEntry(entries, "installCommand", InstallCommand);
        AddEntry(entries, "startCommand", StartCommand);
        AddEntry(entries, "framework", Framework);
        AddEntry(entries, "role", Role);
        return entries;
    }

    private static void AddEntry(Dictionary<string, string> entries, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            entries[key] = value;
        }
    }
}
