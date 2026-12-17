using System.Text.Json;
using DeployAI.Core.Deployments;
using DeployAI.Core.Deployments.Generation;
using DeployAI.Core.Detection;
using DeployAI.Infrastructure.Detection.Deno;
using DeployAI.Infrastructure.Detection.Dotnet;
using DeployAI.Infrastructure.Detection.Elixir;
using DeployAI.Infrastructure.Detection.Explicit;
using DeployAI.Infrastructure.Detection.Frameworks;
using DeployAI.Infrastructure.Detection.Go;
using DeployAI.Infrastructure.Detection.Java;
using DeployAI.Infrastructure.Detection.Php;
using DeployAI.Infrastructure.Detection.Python;
using DeployAI.Infrastructure.Detection.Ruby;
using DeployAI.Infrastructure.Detection.Rust;

namespace DeployAI.Infrastructure.Detection;

/// <summary>
/// The detection pipeline (DD-2; research §6.1 steps 5–11): the workspace map, the per-ecosystem
/// detectors, the explicit-config tier and the build-context resolver composed into the one
/// <see cref="DetectionResult"/> every consumer reads. Pure: it reads only the snapshot it is handed,
/// so it holds no GitHub client and does no I/O.
/// </summary>
/// <remarks>
/// <para>
/// Before this, "where is the app", "what builds it" and "is it a website or a server" each had two or
/// three independent answers (D1–D20 in <c>docs/research/deployat-current-detection.md</c>), re-derived
/// at deploy time by whichever component asked. D1 is the shape of all of them: a root
/// <c>package.json</c> that only installs husky made the repository root a Node server, and the .NET
/// API under <c>src/</c> was never looked for, because the first answer found stopped the search.
/// Here every unit is mapped first, every candidate is detected, and only then is a plan chosen.
/// </para>
/// <para>
/// <c>Detect(snapshot, overrides)</c> is <c>DetectionOverrides.Apply(Detect(snapshot, []), overrides)</c>:
/// detection proper never reads overrides, so the override-free result is the same for every project
/// on the repository and is what the snapshot store caches. The plan shape is part of what
/// <see cref="DetectionOverrides.Apply"/> recomputes (<see cref="DetectionPlan"/>), so a cached result
/// with the user's answers applied plans the same as a fresh detection with them.
/// </para>
/// </remarks>
public sealed partial class DetectionPipeline : IDetectionPipeline
{
    /// <summary>The detector name on every <see cref="Evidence"/> the pipeline writes itself.</summary>
    public const string DetectorName = "detection-pipeline";

    /// <summary>The highest confidence a unit under an examples/templates/fixtures-style directory keeps.</summary>
    internal const double ExampleDirectoryConfidence = 0.3;

    /// <summary>
    /// The confidence of a deployable that exists only because the user wrote a Dockerfile for it: the
    /// file says how it builds, not what it is.
    /// </summary>
    internal const double DockerfileOnlyConfidence = 0.5;

    /// <summary>A static site is the weakest signal there is: one <c>index.html</c> with no manifest.</summary>
    internal const double StaticSiteConfidence = 0.6;

    /// <summary>
    /// The release command of a .NET server on DeployAt's own image: none, because that image's
    /// ENTRYPOINT applies the EF Core migrations bundle before the app starts (doc 14 DD-10).
    /// </summary>
    internal const string DotnetMigratesInItsEntrypoint =
        "DeployAt's own .NET image applies EF Core migrations in its entrypoint before the app starts, so no separate release command runs";

    /// <inheritdoc />
    /// <remarks>
    /// 1: the first pipeline (plan item 1.13). 2: Procfile, <c>render.yaml</c>, Railway and
    /// <c>deployat.json</c> declarations are applied, with release commands and declared processes
    /// (plan item 1.23); a result cached by version 1 never looked at them, so it is stale.
    /// 3: Python units are detected, uv workspaces mapped and a root Procfile's processes bound to the
    /// unit each one names (plan item 1.37); a version-2 result called every Python unit undetectable,
    /// so it is stale.
    /// 4: Go and Rust units are detected, <c>go.work</c> and Cargo workspaces mapped, and an ASP.NET SPA
    /// template's <c>ClientApp</c> is part of its web project rather than a website of its own (plan item
    /// 1.40); a version-3 result called every Go and Rust unit undetectable and made fixture 10 two
    /// targets, so it is stale.
    /// 5: the overlapping-solution and Angular two-application questions carry what each candidate sets
    /// (<see cref="Ambiguity.Alternatives"/>, plan item 1.42); a version-4 result's questions carry none,
    /// so a solution or angularProject choice could never apply to it, and it is stale.
    /// 6: Prisma, Django and Alembic release commands are inferred (plan item 2.4); a version-5 result
    /// never looked, so it is stale.
    /// 7: PHP units are detected — Laravel, Symfony and plain PHP servers on Nixpacks, Laravel's
    /// <c>artisan migrate</c> release — and a Laravel app's Vite <c>package.json</c> is its asset build, not
    /// a website of its own (plan item 2.8); a version-6 result deployed fixture 34 as a static Vite site
    /// and dropped the PHP app, so it is stale.
    /// 8: Ruby units are detected — Rails and Rack servers on Nixpacks, Rails' <c>rails db:migrate</c>
    /// release (plan item 2.11); a version-7 result reported every Ruby unit as undetectable, so it is stale.
    /// 9: <c>pom.xml</c> and <c>build.gradle(.kts)</c> are read and Java units detected — single-module Spring
    /// Boot servers on Nixpacks, multi-module builds left undecided with why (plan item 2.13); a version-8
    /// result never saw a Java unit at all and reported a Spring Boot repository as nothing to deploy, so it
    /// is stale.
    /// 10: <c>mix.exs</c> is read and Elixir units detected — Phoenix and Plug servers on Nixpacks, Phoenix's
    /// <c>mix ecto.migrate</c> release, umbrella apps left undecided with why (plan item 2.20); a version-9
    /// result never saw an Elixir unit and reported a Phoenix repository as nothing to deploy, so it is stale.
    /// 11: <c>deno.json</c> / <c>deno.jsonc</c> are read and Deno units detected — Fresh and plain Deno servers on
    /// Nixpacks routed to 8000, and a <c>package.json</c> beside a Deno config withheld rather than deployed as
    /// Node (plan item 2.23); a version-10 result planned nothing for a Fresh repository, or planned the wrong
    /// runtime for one that also carries a <c>package.json</c>, so it is stale.
    /// 12: Bun servers are detected — Elysia, Hono, and a plain Bun package started with <c>bun run &lt;module&gt;</c>
    /// when a Bun lockfile is committed; a Hono Cloudflare Worker is withheld with why (plan item 2.25); a
    /// version-11 result planned nothing for an Elysia repository with no start script, so it is stale.
    /// 13: multi-module Maven and Gradle builds are mapped as JVM workspaces, and a Spring Boot module is a
    /// Nixpacks server built from the root with its own build and start (plan item 2.27); a version-12 result
    /// called the aggregator Tooling and every module undecided, deploying nothing, so it is stale.
    /// 14: a declared process carries its schedule (a Render cron's <c>schedule</c>, Railway's
    /// <c>deploy.cronSchedule</c>, <c>deployat.json</c>'s <c>schedule</c>), and the result records the
    /// datastores compose files pull as stock images (plan item 3.3); a version-13 result dropped both, so a
    /// later plan would have had to read the repository again to learn them (DD-2), so it is stale.
    /// 15: a <c>render.yaml</c>'s <c>databases[]</c> and <c>keyvalue</c>/<c>redis</c> services are recorded as
    /// declared datastores beside the compose ones (plan item 3.29); a version-14 result never read render.yaml
    /// datastores and reported a Blueprint's Postgres and Key Value as none, so it is stale.
    /// 16: the persistent volumes the repository declares for an app it builds — a built compose service's
    /// named volumes, a <c>render.yaml</c> service's <c>disk</c> — are recorded (plan item 3.41); a version-15
    /// result never looked, so it could not tell a repository with none from one it did not read, so it is stale.
    /// 17: a .NET project that sets no TargetFramework takes the one its nearest Directory.Build.props declares,
    /// with that file as evidence; a version-16 result called Applyat's net10.0 API "could not tell", so it is stale.
    /// 18: a deploy config file in a directory holding several apps is bound to the one its Dockerfile path is in,
    /// and the plan takes that app as the repository's choice; an SPA folder records the project that builds it,
    /// and a server that serves its own SPA is not paired with another website. A version-17 result asked iDaara
    /// which app its root railway.toml was for and which server to deploy, then paired iDaara.Server with an
    /// unrelated site, so it is stale. Changed first without this bump, the fix was invisible in the app: the
    /// cached version-17 answer for that commit kept being served. Also in 18: a Railway file whose
    /// <c>dockerfilePath</c> exists only under one app folder below it builds from that folder, Railway's
    /// service root; a version-17 result asked YemeniCommunity which folder its root railway.json was for.
    /// 19: a render.yaml service with no rootDir whose start command changes into one app is that app's, its
    /// commands rewritten to run from there. YemeniCommunity's root render.yaml was still asked which folder
    /// it was for after 18 fixed its railway.json — and the version-18 result cached before that fix kept
    /// being served, so the repository showed the railway.json question too, though 18 answered it.
    /// 20: a deploy file naming a Dockerfile in no app's folder belongs to the one app detection builds with
    /// that Dockerfile. DeployAt's own root railway.toml names src/Dockerfile, which builds src/DeployAI.Api;
    /// a version-19 result asked which of three apps the file was for.
    /// </remarks>
    public int Version => 20;

    /// <summary>
    /// The ecosystems a detector covers. A candidate unit of any other ecosystem is undetectable, and a
    /// result that deploys nothing names it rather than reading as "no app found". One set, so the
    /// pipeline and whatever reports undetectable units cannot disagree on which they are.
    /// </summary>
    public static IReadOnlySet<Ecosystem> DetectableEcosystems { get; } =
        new HashSet<Ecosystem> { Ecosystem.Node, Ecosystem.DotNet, Ecosystem.Python, Ecosystem.Go, Ecosystem.Rust, Ecosystem.Php, Ecosystem.Ruby, Ecosystem.Java, Ecosystem.Elixir, Ecosystem.Deno, Ecosystem.Static };

    /// <inheritdoc />
    public DetectionResult Detect(RepositorySnapshot snapshot, IReadOnlyList<SpecOverride> overrides)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(overrides);
        return DetectionOverrides.Apply(DetectRaw(snapshot), overrides);
    }

    /// <summary>Detection proper: the override-free result.</summary>
    private DetectionResult DetectRaw(RepositorySnapshot snapshot)
    {
        var map = WorkspaceMap.Build(snapshot);
        var explicitConfig = ExplicitConfig.Read(snapshot);
        var run = new Run(snapshot, map);
        run.Ambiguities.AddRange(map.Ambiguities);
        run.Reasons.AddRange(map.InconclusiveReasons);

        // A Dockerfile under a hidden directory is tooling's, never the app's build: .devcontainer's is
        // the editor's container. Read as a user Dockerfile, it became a server beside the real app and,
        // with no EXPOSE, made the whole result inconclusive.
        var dockerfiles = explicitConfig.Dockerfiles.Where(d => !InHiddenDirectory(d.Path)).ToList();
        var ignored = explicitConfig.Dockerfiles.Where(d => InHiddenDirectory(d.Path)).Select(d => d.Path + ": ").ToList();
        run.Reasons.AddRange(explicitConfig.InconclusiveReasons
            .Where(r => !ignored.Any(prefix => r.StartsWith(prefix, StringComparison.Ordinal))));

        foreach (var unit in map.Units)
            DetectUnit(run, unit);

        ApplyDockerfiles(run, dockerfiles);
        ApplyDeclarations(run, explicitConfig.Services, dockerfiles);

        var deployables = run.Deployables
            .OrderBy(d => d.AppRoot, StringComparer.Ordinal)
            .ThenBy(d => d.ManifestPath ?? string.Empty, StringComparer.Ordinal)
            .ToList();

        AskWhereInconclusiveContextsBuild(run, deployables);
        AddBuildContextsToSolutionAlternatives(run, deployables);

        // A unit a detector read and decided does not deploy says what it is and why (plan item 1.37):
        // fixture 14's MkDocs requirements file is tooling, not "a Python app DeployAt cannot detect".
        var units = map.Units
            .Select(u => run.NotDeployed.TryGetValue(u.ManifestPath, out var why)
                ? u with { Kind = why.Kind, NotDeployedReason = why.Reason }
                : u)
            .ToList();
        var plan = DetectionPlan.Choose(
            deployables,
            units,
            run.Ambiguities,
            new HashSet<string>(StringComparer.Ordinal),
            members => ComposeCovering(members, explicitConfig.ComposeFiles)?.Path);
        run.Ambiguities.AddRange(plan.Ambiguities);

        if (deployables.Count == 0)
        {
            run.Reasons.AddRange(run.Undetectable.Select(u =>
                $"found a {EcosystemName(u.Ecosystem)} app at {Label(u.AppRoot)}; DeployAt cannot detect {EcosystemName(u.Ecosystem)} yet"));
            // Fixture 32: a listing that could not see everything must never read as "no app found".
            if (snapshot.Unreadable.Count > 0)
                run.Reasons.Add(
                    "DeployAt found nothing to deploy, but parts of the repository could not be read, so something to deploy may be in them.");
        }

        var reasons = run.Reasons.Distinct(StringComparer.Ordinal).ToList();
        return new DetectionResult(
            snapshot.CommitSha,
            Version,
            map.Workspaces,
            units,
            deployables,
            run.Ambiguities,
            [],
            reasons.Count > 0,
            reasons,
            plan.Shape,
            plan.ComposePath,
            run.Processes
                .OrderBy(p => p.UnitPath, StringComparer.Ordinal)
                .ThenBy(p => p.Name, StringComparer.Ordinal)
                .ToList(),
            // Every compose file, deployed or not (plan item 3.3): fixture 20's postgres:16 and redis:7
            // were dropped here before, so nothing could say the repository runs a database beside its apps.
            // A compose file that could not be read is already an inconclusive reason above. A render.yaml's
            // databases and key-value stores join them (plan item 3.29); its unread entries are reasons too.
            explicitConfig.ComposeFiles
                .SelectMany(ComposeEvidenceReader.Datastores)
                .Concat(explicitConfig.PlatformConfigs.SelectMany(PlatformConfigReader.RenderDatastores))
                .OrderBy(d => d.SourcePath, StringComparer.Ordinal)
                .ThenBy(d => d.Name, StringComparer.Ordinal)
                .ToList(),
            DeclaredVolumes(explicitConfig, deployables));
    }

    /// <summary>
    /// The volumes the repository declares for the apps it builds (plan item 3.41), in file order: every
    /// user compose file, deployed or not, as with datastores, and every <c>render.yaml</c>. DeployAt's own
    /// generated compose file is its output, not the repository declaring a volume. A compose service built
    /// from a shared context with an app's own Dockerfile (a monorepo root context) is recorded against the
    /// deployable it builds, not the context, which is no unit at all.
    /// </summary>
    private static List<DeclaredVolume> DeclaredVolumes(ExplicitConfigResult explicitConfig, IReadOnlyList<DeployableUnit> deployables)
    {
        var volumes = new List<DeclaredVolume>();
        foreach (var compose in explicitConfig.ComposeFiles.Where(c => !c.GeneratedByDeployAt))
        {
            foreach (var volume in ComposeEvidenceReader.Volumes(compose))
            {
                var service = compose.Services.First(s => s.Name == volume.ServiceName);
                var built = volume.UnitPath is null || deployables.Any(d => d.AppRoot == volume.UnitPath)
                    ? null
                    : deployables.FirstOrDefault(d => Builds(service, d));
                volumes.Add(built is null ? volume : volume with { UnitPath = built.AppRoot });
            }
        }

        volumes.AddRange(explicitConfig.PlatformConfigs.SelectMany(PlatformConfigReader.RenderVolumes));
        return volumes
            .OrderBy(v => v.SourcePath, StringComparer.Ordinal)
            .ToList();
    }

    // ---- Per unit -------------------------------------------------------------------------------

    private static void DetectUnit(Run run, Unit unit)
    {
        // Libraries and tests shape a build context; they never deploy on their own. Tooling is a
        // workspace root's own manifest — D4: a Turborepo root's `turbo start` was deployed as a server.
        if (unit.Kind is not (UnitKind.Application or UnitKind.Unknown))
            return;

        // Fixture 34: a Laravel app's package.json only builds its Vite assets. Detected as a Node unit it
        // deployed as a static website serving 'dist', a folder Laravel never writes, while the PHP app on
        // the same app root was dropped — and two deployables on one app root leave a target bound by app
        // root unable to tell which it is (DeclaredProcess remarks).
        if (unit.Ecosystem == Ecosystem.Node && AssetBuildOfAPhpServer(run, unit) is { } assets)
        {
            run.NotDeployed[unit.ManifestPath] = (UnitKind.Tooling, assets);
            return;
        }

        // Nixpacks' provider order puts Deno before Node, so a directory with both a deno.json and a
        // package.json builds with Deno whatever DeployAt says. Deployed as Node it would be started with a
        // Node command Deno never runs; until DeployAt asks which runtime is meant, the Node unit is withheld.
        if (unit.Ecosystem == Ecosystem.Node && run.Map.Units.Any(u => u.Ecosystem == Ecosystem.Deno && u.AppRoot == unit.AppRoot))
        {
            run.NotDeployed[unit.ManifestPath] = (unit.Kind, NodeBesideDenoReason);
            return;
        }

        var context = BuildContextResolver.Resolve(unit, run.Map, run.Snapshot);
        var deployable = unit.Ecosystem switch
        {
            Ecosystem.Node => DetectNode(run, unit, context),
            Ecosystem.DotNet => DetectDotnet(run, unit, context),
            Ecosystem.Python => DetectPython(run, unit, context),
            Ecosystem.Go => DetectGo(run, unit, context),
            Ecosystem.Rust => DetectRust(run, unit, context),
            Ecosystem.Php => DetectPhp(run, unit, context),
            Ecosystem.Ruby => DetectRuby(run, unit, context),
            Ecosystem.Java => DetectJava(run, unit, context),
            Ecosystem.Elixir => DetectElixir(run, unit, context),
            Ecosystem.Deno => DetectDeno(run, unit, context),
            Ecosystem.Static => DetectStatic(unit),
            _ => null,
        };

        if (!DetectableEcosystems.Contains(unit.Ecosystem))
            run.Undetectable.Add(unit);

        if (deployable is null)
            return;

        // Fixture 30: twenty examples/*/package.json beside one real app are not a twenty-way question.
        if (unit.InExampleDirectory)
            deployable = deployable with { Confidence = Math.Min(deployable.Confidence, ExampleDirectoryConfidence) };
        run.Deployables.Add(deployable);
    }

    private static DeployableUnit? DetectNode(Run run, Unit unit, ResolvedBuildContext context)
    {
        var workspace = run.Map.Workspaces.FirstOrDefault(w =>
            w.Ecosystem == Ecosystem.Node && unit.WorkspaceRootPath is not null && w.Path == unit.WorkspaceRootPath);
        if (workspace is null)
            return null;

        var detection = NodeFrameworkDetector.Detect(unit, workspace, run.Snapshot);
        run.Ambiguities.AddRange(detection.Ambiguities);
        if (detection.NotDeployedKind is { } kind && detection.NotDeployedReason is { } reason)
        {
            run.NotDeployed[unit.ManifestPath] = (kind, reason);
            return null;
        }

        UnitRole role;
        double confidence;
        if (detection.Role is { } detected)
        {
            role = detected;
            confidence = detection.Framework.Confidence;
        }
        else if (FirstCandidateRole(detection.Ambiguities) is { } candidate)
        {
            // D5's neighbour: the matches disagree on the role. The unit still deploys — a question
            // with no deployable behind it could never be answered — as the first candidate, at
            // confidence 0 so nothing mistakes the placeholder for an answer. A role override settles it.
            role = candidate;
            confidence = 0;
        }
        else
        {
            return null;
        }

        var slug = detection.Framework.Value;
        var builder = NodeBuilder(role, slug, detection);
        return new DeployableUnit(
            unit.AppRoot,
            role,
            detection.Framework,
            NodeRuntime(run.Snapshot, unit, workspace),
            new DetectedBuild(
                builder,
                context.BuildContext,
                context.WorkingDirectory,
                detection.InstallCommand,
                detection.BuildCommand,
                detection.OutputDirectory,
                DockerfilePathFor(builder)),
            new DetectedRun(
                detection.StartCommand,
                detection.Port,
                DetectedValue<string>.NotApplicable("DeployAt knows no health endpoint for this Node app"),
                // Only code that runs as a server runs migrations before it starts: a server, or a website that
                // renders on one (the Next.js test app's Prisma migrations, 2026-12-15). Null leaves "nothing
                // declares one".
                role == UnitRole.Server ||
                (role == UnitRole.Website && SsrFrontendFrameworks.RendersOnServer(slug, detection.StartCommand.Value))
                    ? NodeFrameworkDetector.ReleaseCommand(unit, workspace, run.Snapshot)
                    : null),
            confidence,
            unit.ManifestPath);
    }

    private static UnitRole? FirstCandidateRole(IReadOnlyList<Ambiguity> ambiguities)
    {
        var question = ambiguities.FirstOrDefault(a => a.Field == SpecOverrideFields.Role && a.Candidates.Count > 0);
        return question is null ? null : ParseRole(question.Candidates[0]);
    }

    private static UnitRole? ParseRole(string text)
    {
        if (DeploymentPartRoles.Is(text, DeploymentPartRoles.Website))
            return UnitRole.Website;
        if (DeploymentPartRoles.Is(text, DeploymentPartRoles.Server))
            return UnitRole.Server;
        foreach (var role in Enum.GetValues<UnitRole>())
        {
            if (string.Equals(role.ToString(), text, StringComparison.OrdinalIgnoreCase))
                return role;
        }

        return null;
    }

    /// <summary>
    /// A website whose framework compiles its public variables into the bundle builds on DeployAt's
    /// own Dockerfile: Nixpacks builds see none of the app's environment, so the bundle ships without
    /// them and nothing fails until a browser asks for one.
    /// </summary>
    private static DetectedValue<Builder> NodeBuilder(UnitRole role, string? slug, NodeUnitDetection detection)
    {
        var evidence = detection.Framework.Evidence.ToArray();
        if (role == UnitRole.Website && SsrFrontendFrameworks.Inlines(slug))
        {
            var what = detection.PublicEnvPrefix is { } prefix ? $"{prefix}*" : "its environment";
            return DetectedValue<Builder>.Defaulted(Builder.OwnedDockerfile,
                $"{slug} inlines {what} at build time; Nixpacks builds see none of the app's environment", evidence);
        }

        if (slug == "static" && detection.BuildCommand.Status is not (DetectionStatus.Detected or DetectionStatus.Defaulted))
            return evidence.Length > 0
                ? DetectedValue<Builder>.Detected(Builder.Static, detection.Framework.Confidence, evidence)
                : DetectedValue<Builder>.Defaulted(Builder.Static, "a static site is served as it is");

        return DetectedValue<Builder>.Defaulted(Builder.Nixpacks,
            "no Dockerfile, and nothing the app needs at build time that Nixpacks cannot give it", evidence);
    }

    /// <summary>The Node version the repository pins, nearest first.</summary>
    private static DetectedValue<string> NodeRuntime(RepositorySnapshot snapshot, Unit unit, WorkspaceRoot workspace)
    {
        foreach (var file in new[] { ".nvmrc", ".node-version" })
        {
            if (PinnedVersion(snapshot, RepositoryPath.Combine(unit.AppRoot, file)!) is { } pinned)
                return pinned;
        }

        if (snapshot.TryReadText(unit.ManifestPath, out var text)
            && SnapshotManifests.ParseJsonObject(text) is { } package
            && package.TryGetProperty("engines", out var engines) && engines.ValueKind == JsonValueKind.Object
            && SnapshotManifests.StringProperty(engines, "node") is { Length: > 0 } range)
            return DetectedValue<string>.Detected(range, 0.8,
                new Evidence(unit.ManifestPath, $"engines.node is {range}", DetectorName, EvidenceTiers.OwnManifest));

        if (workspace.Path != unit.AppRoot)
        {
            foreach (var file in new[] { ".nvmrc", ".node-version" })
            {
                if (PinnedVersion(snapshot, RepositoryPath.Combine(workspace.Path, file)!) is { } pinned)
                    return pinned;
            }
        }

        return DetectedValue<string>.NotApplicable(
            "nothing pins a Node version (.nvmrc, .node-version or engines.node), so the builder chooses one");
    }

    private static DetectedValue<string>? PinnedVersion(RepositorySnapshot snapshot, string path)
    {
        if (!snapshot.TryReadText(path, out var text) || text.Trim() is not { Length: > 0 } version)
            return null;
        return DetectedValue<string>.Detected(version, 0.9,
            new Evidence(path, $"{RepositoryPath.FileName(path)} pins Node {version}", DetectorName, EvidenceTiers.ExplicitConfig));
    }

    private static DeployableUnit? DetectDotnet(Run run, Unit unit, ResolvedBuildContext context)
    {
        var detection = DotnetUnitDetector.Detect(unit, context.WorkingDirectory.Value ?? unit.AppRoot, run.Snapshot);
        if (detection.Role is not { } role)
            return null;

        return new DeployableUnit(
            unit.AppRoot,
            role,
            detection.Framework,
            detection.RuntimeVersion,
            new DetectedBuild(
                detection.Builder,
                context.BuildContext,
                context.WorkingDirectory,
                DetectedValue<string>.NotApplicable("dotnet publish restores the project's packages itself"),
                detection.BuildCommand,
                detection.OutputDirectory,
                DockerfilePathFor(detection.Builder)),
            new DetectedRun(detection.StartCommand, detection.Port, detection.HealthPath,
                detection.Builder.Value == Builder.OwnedDockerfile
                    ? DetectedValue<string>.NotApplicable(DotnetMigratesInItsEntrypoint)
                    : null),
            detection.Framework.Confidence,
            unit.ManifestPath);
    }

    /// <summary>
    /// A Python unit (plan item 1.37). One that does not deploy — documentation tooling, a library or CLI
    /// — is recorded with why, so the result's unit says so instead of "DeployAt cannot detect Python".
    /// </summary>
    private static DeployableUnit? DetectPython(Run run, Unit unit, ResolvedBuildContext context)
    {
        var workspace = run.Map.Workspaces.FirstOrDefault(w =>
            w.Ecosystem == Ecosystem.Python && unit.WorkspaceRootPath is not null && w.Path == unit.WorkspaceRootPath);
        var detection = PythonUnitDetector.Detect(unit, workspace, run.Snapshot, context.WorkingDirectory.Value ?? unit.AppRoot);
        // A read failure repeats the map's reason word for word (deduplicated at the end); a parse
        // failure is the detector's alone, since the map only asks whether the text was read.
        run.Reasons.AddRange(detection.Unread ?? []);
        if (detection.NotDeployedKind is { } kind && detection.NotDeployedReason is { } reason)
            run.NotDeployed[unit.ManifestPath] = (kind, reason);
        if (detection.Role is not { } role)
            return null;

        var builder = DetectedValue<Builder>.Defaulted(Builder.Nixpacks,
            "no Dockerfile; Nixpacks builds Python apps today, and Phase 2's builder ladder decides whether Railpack does instead",
            detection.Framework.Evidence.ToArray());
        return new DeployableUnit(
            unit.AppRoot,
            role,
            detection.Framework,
            detection.RuntimeVersion,
            new DetectedBuild(
                builder,
                context.BuildContext,
                context.WorkingDirectory,
                detection.InstallCommand,
                DetectedValue<string>.NotApplicable("a Python app has no build step; installing its dependencies is all it needs"),
                DetectedValue<string>.NotApplicable("a Python app runs from its source; there is no build output"),
                DockerfilePathFor(builder)),
            new DetectedRun(
                detection.StartCommand,
                detection.Port,
                DetectedValue<string>.NotApplicable("DeployAt knows no health endpoint for this Python app"),
                detection.ReleaseCommand),
            detection.Framework.Confidence,
            unit.ManifestPath);
    }

    /// <summary>
    /// A Go module (plan item 1.40). Its other binaries that are jobs or workers are recorded as declared
    /// processes, not deployed (fixture 19); a module with no program is a library, and says so.
    /// </summary>
    private static DeployableUnit? DetectGo(Run run, Unit unit, ResolvedBuildContext context)
    {
        var detection = GoUnitDetector.Detect(unit, context.WorkingDirectory.Value ?? unit.AppRoot, run.Snapshot);
        if (detection.NotDeployedKind is { } kind && detection.NotDeployedReason is { } reason)
            run.NotDeployed[unit.ManifestPath] = (kind, reason);
        run.Processes.AddRange(detection.Processes);
        if (detection.Question is { } question)
            Ask(run, question.Field, question.UnitPath, question.Candidates, question.Reason);
        if (detection.Role is not { } role)
            return null;

        return CompiledServer(unit, context, role, detection.Framework, detection.RuntimeVersion,
            detection.BuildCommand, detection.StartCommand, detection.Port, detection.Confidence,
            "go build downloads the module's dependencies itself", "Go");
    }

    /// <summary>
    /// A Rust crate (plan item 1.40). A binary with no web framework is a CLI or job and is recorded with
    /// why (fixture 13), never deployed as a server.
    /// </summary>
    private static DeployableUnit? DetectRust(Run run, Unit unit, ResolvedBuildContext context)
    {
        var detection = RustUnitDetector.Detect(unit, run.Snapshot);
        if (detection.Unread is { } unread)
            run.Reasons.Add(unread);
        if (detection.NotDeployedKind is { } kind && detection.NotDeployedReason is { } reason)
            run.NotDeployed[unit.ManifestPath] = (kind, reason);
        if (detection.Question is { } question)
            Ask(run, question.Field, question.UnitPath, question.Candidates, question.Reason);
        if (detection.Role is not { } role)
            return null;

        return CompiledServer(unit, context, role, detection.Framework, detection.RuntimeVersion,
            detection.BuildCommand, detection.StartCommand, detection.Port, detection.Confidence,
            "cargo build fetches the crate's dependencies itself", "Rust");
    }

    /// <summary>
    /// A <c>composer.json</c> unit (plan item 2.8): a Laravel, Symfony or plain PHP server built by
    /// Nixpacks' PHP provider, never a static site; a Composer package that serves nothing says so.
    /// </summary>
    private static DeployableUnit? DetectPhp(Run run, Unit unit, ResolvedBuildContext context)
    {
        var detection = PhpDetection(run, unit);
        if (detection.Unread is { } unread)
            run.Reasons.Add(unread);
        if (detection.NotDeployedKind is { } kind && detection.NotDeployedReason is { } reason)
            run.NotDeployed[unit.ManifestPath] = (kind, reason);
        if (detection.Role is not { } role)
            return null;

        var builder = DetectedValue<Builder>.Defaulted(Builder.Nixpacks,
            "no Dockerfile; Nixpacks' PHP provider serves the app with nginx and php-fpm and runs its asset build",
            detection.Framework.Evidence?.ToArray() ?? []);
        return new DeployableUnit(
            unit.AppRoot,
            role,
            detection.Framework,
            detection.RuntimeVersion,
            new DetectedBuild(
                builder,
                context.BuildContext,
                context.WorkingDirectory,
                detection.InstallCommand,
                detection.BuildCommand,
                DetectedValue<string>.NotApplicable("a PHP app is served from its source; there is no build output"),
                DockerfilePathFor(builder)),
            new DetectedRun(detection.StartCommand, detection.Port, detection.HealthPath, detection.ReleaseCommand),
            detection.Framework.Confidence,
            unit.ManifestPath);
    }

    /// <summary>
    /// A <c>Gemfile</c> unit (plan item 2.11): a Rails or Rack server built by Nixpacks' Ruby provider; a gem
    /// or a Gemfile of tooling says what it is instead of "DeployAt cannot detect Ruby".
    /// </summary>
    private static DeployableUnit? DetectRuby(Run run, Unit unit, ResolvedBuildContext context)
    {
        var detection = RubyUnitDetector.Detect(unit, run.Snapshot);
        if (detection.Unread is { } unread)
            run.Reasons.Add(unread);
        if (detection.NotDeployedKind is { } kind && detection.NotDeployedReason is { } reason)
            run.NotDeployed[unit.ManifestPath] = (kind, reason);
        if (detection.Role is not { } role)
            return null;

        var builder = DetectedValue<Builder>.Defaulted(Builder.Nixpacks,
            "no Dockerfile; Nixpacks' Ruby provider installs the gems and starts the app",
            detection.Framework.Evidence?.ToArray() ?? []);
        return new DeployableUnit(
            unit.AppRoot,
            role,
            detection.Framework,
            detection.RuntimeVersion,
            new DetectedBuild(
                builder,
                context.BuildContext,
                context.WorkingDirectory,
                detection.InstallCommand,
                detection.BuildCommand,
                DetectedValue<string>.NotApplicable("a Ruby app runs from its source; there is no build output"),
                DockerfilePathFor(builder)),
            new DetectedRun(detection.StartCommand, detection.Port, detection.HealthPath, detection.ReleaseCommand),
            detection.Framework.Confidence,
            unit.ManifestPath);
    }

    /// <summary>
    /// A <c>pom.xml</c> or <c>build.gradle(.kts)</c> unit (plan item 2.13): a single-module Spring Boot app
    /// built by Nixpacks' Java provider. A module of a multi-module build is undecided with why, never
    /// deployed from its own directory, which cannot build without its parent.
    /// </summary>
    private static DeployableUnit? DetectJava(Run run, Unit unit, ResolvedBuildContext context)
    {
        var detection = JavaUnitDetector.Detect(unit, run.Snapshot);
        if (detection.Undecided is { } undecided)
            run.Reasons.Add(undecided);
        if (detection.NotDeployedKind is { } kind && detection.NotDeployedReason is { } reason)
            run.NotDeployed[unit.ManifestPath] = (kind, reason);
        if (detection.Question is { } question)
            Ask(run, question.Field, question.UnitPath, question.Candidates, question.Reason);
        if (detection.Role is not { } role)
            return null;

        // A module of a multi-module build (plan item 2.27) is settled on Nixpacks: Defaulted, the config sync
        // sends nothing, and Coolify builds the target's own folder — the module's, where no reactor exists.
        var builder = detection.BuildsFromRoot is { } root
            ? DetectedValue<Builder>.Detected(Builder.Nixpacks, 0.9, [root, .. detection.Framework.Evidence ?? []])
            : DetectedValue<Builder>.Defaulted(Builder.Nixpacks,
                "no Dockerfile; Nixpacks' Java provider builds the jar and starts it",
                detection.Framework.Evidence?.ToArray() ?? []);
        return new DeployableUnit(
            unit.AppRoot,
            role,
            detection.Framework,
            detection.RuntimeVersion,
            new DetectedBuild(
                builder,
                context.BuildContext,
                context.WorkingDirectory,
                detection.InstallCommand,
                detection.BuildCommand,
                DetectedValue<string>.NotApplicable("a Java app runs the jar its build writes; there is no output directory to serve"),
                DockerfilePathFor(builder)),
            new DetectedRun(detection.StartCommand, detection.Port, detection.HealthPath, detection.ReleaseCommand),
            detection.Confidence,
            unit.ManifestPath);
    }

    /// <summary>
    /// A <c>mix.exs</c> unit (plan item 2.20): a Phoenix or Plug server, or an OTP worker, built by Nixpacks'
    /// Elixir provider. An umbrella app is undecided with why, never deployed from its own directory, which
    /// cannot compile without the umbrella's shared deps.
    /// </summary>
    private static DeployableUnit? DetectElixir(Run run, Unit unit, ResolvedBuildContext context)
    {
        var detection = ElixirUnitDetector.Detect(unit, run.Snapshot);
        if (detection.Unread is { } unread)
            run.Reasons.Add(unread);
        if (detection.NotDeployedKind is { } kind && detection.NotDeployedReason is { } reason)
            run.NotDeployed[unit.ManifestPath] = (kind, reason);
        if (detection.Role is not { } role)
            return null;

        var builder = DetectedValue<Builder>.Defaulted(Builder.Nixpacks,
            "no Dockerfile; Nixpacks' Elixir provider builds with MIX_ENV=prod",
            detection.Framework.Evidence?.ToArray() ?? []);
        return new DeployableUnit(
            unit.AppRoot,
            role,
            detection.Framework,
            detection.RuntimeVersion,
            new DetectedBuild(
                builder,
                context.BuildContext,
                context.WorkingDirectory,
                detection.InstallCommand,
                detection.BuildCommand,
                DetectedValue<string>.NotApplicable("an Elixir app runs from its compiled build; there is no output directory to serve"),
                DockerfilePathFor(builder)),
            new DetectedRun(detection.StartCommand, detection.Port, detection.HealthPath, detection.ReleaseCommand),
            detection.Framework.Confidence,
            unit.ManifestPath);
    }

    /// <summary>Why a <c>package.json</c> beside a <c>deno.json(c)</c> is not deployed as Node (plan item 2.23).</summary>
    internal const string NodeBesideDenoReason =
        "both deno.json and package.json are here; Nixpacks builds it with Deno, and DeployAt does not yet decide which runtime you mean";

    /// <summary>
    /// A <c>deno.json</c> / <c>deno.jsonc</c> unit (plan item 2.23): a Fresh or plain Deno server built by
    /// Nixpacks' Deno provider, or a JSR package. Nothing to start is undecided with why, never a library.
    /// </summary>
    private static DeployableUnit? DetectDeno(Run run, Unit unit, ResolvedBuildContext context)
    {
        var detection = DenoUnitDetector.Detect(unit, run.Snapshot);
        if (detection.Unread is { } unread)
            run.Reasons.Add(unread);
        if (detection.NotDeployedKind is { } kind && detection.NotDeployedReason is { } reason)
            run.NotDeployed[unit.ManifestPath] = (kind, reason);
        if (detection.Role is not { } role)
            return null;

        var builder = DetectedValue<Builder>.Defaulted(Builder.Nixpacks,
            "no Dockerfile; Nixpacks' Deno provider builds it, running deno task start when the config declares it",
            detection.Framework.Evidence?.ToArray() ?? []);
        return new DeployableUnit(
            unit.AppRoot,
            role,
            detection.Framework,
            detection.RuntimeVersion,
            new DetectedBuild(
                builder,
                context.BuildContext,
                context.WorkingDirectory,
                detection.InstallCommand,
                detection.BuildCommand,
                DetectedValue<string>.NotApplicable("a Deno server runs from its source; there is no output directory to serve"),
                DockerfilePathFor(builder)),
            new DetectedRun(detection.StartCommand, detection.Port, detection.HealthPath, null),
            detection.Framework.Confidence,
            unit.ManifestPath);
    }

    /// <summary>The PHP detector's answer for <paramref name="unit"/>, computed once per run.</summary>
    private static PhpUnitDetection PhpDetection(Run run, Unit unit)
    {
        if (run.Php.TryGetValue(unit.ManifestPath, out var known))
            return known;

        // The package.json in the same directory, if any: its workspace's manager runs the asset build.
        var node = run.Map.Units.FirstOrDefault(u => u.Ecosystem == Ecosystem.Node && u.AppRoot == unit.AppRoot);
        var workspace = node?.WorkspaceRootPath is { } path
            ? run.Map.Workspaces.FirstOrDefault(w => w.Ecosystem == Ecosystem.Node && w.Path == path)
            : null;
        var detection = PhpUnitDetector.Detect(unit, run.Snapshot, workspace);
        run.Php[unit.ManifestPath] = detection;
        return detection;
    }

    /// <summary>Why a Laravel app's Vite <c>package.json</c> is not a deployable of its own (fixture 34).</summary>
    internal const string LaravelAssetsReason = "builds the Laravel app's front-end assets; the PHP app's build runs it";

    /// <summary>
    /// Why <paramref name="node"/> does not deploy when a PHP app shares its app root. Null when no PHP
    /// server is there and nothing marks the directory as an undecided Laravel app.
    /// </summary>
    private static string? AssetBuildOfAPhpServer(Run run, Unit node)
    {
        var php = run.Map.Units
            .Where(u => u.Ecosystem == Ecosystem.Php && u.AppRoot == node.AppRoot
                        && u.Kind is UnitKind.Application or UnitKind.Unknown)
            .Select(u => (Unit: u, Detection: PhpDetection(run, u)))
            .ToList();

        if (php.Select(p => p.Detection).FirstOrDefault(d => d.Role == UnitRole.Server) is { } server)
        {
            if (server.Framework.Value == "laravel" && PhpUnitDetector.IsLaravelAssetBuild(run.Snapshot, node.ManifestPath))
                return LaravelAssetsReason;
            // Nothing checked that this package.json only builds assets — it may be a server of its own. The
            // reason says only what is known: one app root deploys one app (DeclaredProcess remarks).
            return "a PHP server shares this directory, and one directory deploys as one app: the PHP app deploys, "
                   + "and its Nixpacks build runs this package.json's build script, if it has one";
        }

        // composer.json unread, unparsed, or the listing cut short before its front controller: the PHP app is
        // undecided, not absent. When artisan or laravel-vite-plugin mark this package.json as a Laravel asset
        // build, deploying it as a static site serving 'dist' is fixture 34's bug with an inconclusive flag on.
        if (php.FirstOrDefault(p => p.Detection.Unread is not null) is { Unit: { } undecided }
            && PhpUnitDetector.LooksLikeLaravel(run.Snapshot, node.AppRoot, node.ManifestPath))
        {
            return $"looks like a Laravel app's front-end asset build, and DeployAt could not settle the PHP app beside it "
                   + $"('{undecided.ManifestPath}'), so it is not deployed as a website on its own";
        }

        return null;
    }

    /// <summary>A Go or Rust server: one compiled binary, built by Nixpacks unless a Dockerfile says otherwise.</summary>
    private static DeployableUnit CompiledServer(
        Unit unit, ResolvedBuildContext context, UnitRole role, DetectedValue<string> framework, DetectedValue<string> runtime,
        DetectedValue<string> build, DetectedValue<string> start, DetectedValue<int> port, double confidence,
        string noInstall, string language)
    {
        var builder = DetectedValue<Builder>.Defaulted(Builder.Nixpacks,
            $"no Dockerfile; Nixpacks builds {language} apps today, and Phase 2's builder ladder decides whether Railpack does instead",
            framework.Evidence?.ToArray() ?? []);
        return new DeployableUnit(
            unit.AppRoot,
            role,
            framework,
            runtime,
            new DetectedBuild(
                builder,
                context.BuildContext,
                context.WorkingDirectory,
                DetectedValue<string>.NotApplicable(noInstall),
                build,
                DetectedValue<string>.NotApplicable($"a {language} server is one binary; there is no output directory to serve"),
                DockerfilePathFor(builder)),
            new DetectedRun(
                start,
                port,
                DetectedValue<string>.NotApplicable($"DeployAt knows no health endpoint for this {language} app")),
            confidence,
            unit.ManifestPath);
    }

    /// <summary>Fixture 22: an <c>index.html</c> with no manifest at or above it, served from its own directory.</summary>
    private static DeployableUnit DetectStatic(Unit unit)
    {
        var evidence = new Evidence(unit.ManifestPath,
            $"{unit.ManifestPath} with no package manifest in or above its directory is a static site",
            DetectorName, EvidenceTiers.ConfigFileOnly);
        var notApplicable = "a static site has nothing to install, build or start";
        return new DeployableUnit(
            unit.AppRoot,
            UnitRole.Website,
            DetectedValue<string>.Detected("static", StaticSiteConfidence, evidence),
            DetectedValue<string>.NotApplicable("a static site has no runtime"),
            new DetectedBuild(
                DetectedValue<Builder>.Detected(Builder.Static, StaticSiteConfidence, evidence),
                DetectedValue<string>.Detected(unit.AppRoot, StaticSiteConfidence, evidence),
                DetectedValue<string>.Detected(unit.AppRoot, StaticSiteConfidence, evidence),
                DetectedValue<string>.NotApplicable(notApplicable),
                DetectedValue<string>.NotApplicable(notApplicable),
                DetectedValue<string>.Detected(unit.AppRoot, StaticSiteConfidence, evidence),
                DetectedValue<string>.NotApplicable("a static site is served as it is, with no Dockerfile")),
            new DetectedRun(
                DetectedValue<string>.NotApplicable(notApplicable),
                DetectedValue<int>.NotApplicable("a static site is served by the platform's web server"),
                DetectedValue<string>.NotApplicable("a static site has no health endpoint")),
            StaticSiteConfidence,
            unit.ManifestPath);
    }

    private static DetectedValue<string> DockerfilePathFor(DetectedValue<Builder> builder) =>
        DetectedValue<string>.NotApplicable(builder.Value == Builder.OwnedDockerfile
            ? "DeployAt writes its own Dockerfile when it deploys"
            : "this unit is not built from a Dockerfile");

    // ---- Explicit configuration ------------------------------------------------------------------

    /// <summary>
    /// The explicit tier (doc 14 §2.3): a Dockerfile in the repository says how its app builds, and that
    /// beats anything detection would infer. Contrast Vercel's <c>fallback: true</c>, which builds a Next
    /// app its own way beside the user's Dockerfile (fixture 21).
    /// </summary>
    private static void ApplyDockerfiles(Run run, IReadOnlyList<ExplicitDockerfile> dockerfiles)
    {
        // The user's own file first, and among those the one in the app's own directory: the others
        // that resolve to the same app are evidence, not a second build.
        var ordered = dockerfiles
            .Where(d => d.Owner != DockerfileOwnership.Absent)
            .OrderBy(d => d.Owner == DockerfileOwnership.User ? 0 : 1)
            .ThenBy(d => RepositoryPath.Parent(d.Path) == AppRootOf(d) ? 0 : 1)
            .ThenBy(d => d.Path, StringComparer.Ordinal);

        var claimed = new HashSet<int>();
        foreach (var dockerfile in ordered)
        {
            var appRoot = AppRootOf(dockerfile);
            var index = FindDeployable(run.Deployables, appRoot, dockerfile.EntryManifest.Value);
            if (index >= 0)
            {
                if (!claimed.Add(index))
                    continue;
                run.Deployables[index] = dockerfile.Owner == DockerfileOwnership.User
                    ? BuiltByUserDockerfile(run, run.Deployables[index], dockerfile)
                    : BuiltByOwnedDockerfile(run.Deployables[index], dockerfile);
                continue;
            }

            if (dockerfile.Owner != DockerfileOwnership.User)
                continue;

            // A unit lives there that is not an application — a workspace root's own manifest, a
            // library — so the Dockerfile is evidence only. D4 again otherwise: a Turborepo root's
            // Dockerfile would make the root a server beside the real app.
            var unitsThere = run.Map.Units.Where(u => u.AppRoot == appRoot).ToList();
            if (unitsThere.Count > 0 && unitsThere.All(u => u.Kind is not (UnitKind.Application or UnitKind.Unknown)))
                continue;

            var manifest = dockerfile.EntryManifest.Value
                           ?? unitsThere.FirstOrDefault(u => u.Kind is UnitKind.Application or UnitKind.Unknown)?.ManifestPath;
            run.Deployables.Add(DockerfileOnly(run, dockerfile, appRoot, manifest));
            claimed.Add(run.Deployables.Count - 1);
        }
    }

    /// <summary>The app the Dockerfile runs, or its own directory when the reader could not tell.</summary>
    private static string AppRootOf(ExplicitDockerfile dockerfile) =>
        dockerfile.AppRoot.Value ?? RepositoryPath.Parent(dockerfile.Path) ?? RepositoryPath.Root;

    /// <summary>
    /// The deployable at <paramref name="appRoot"/>; when two share it (D6), the one built from the
    /// Dockerfile's entry manifest.
    /// </summary>
    private static int FindDeployable(List<DeployableUnit> deployables, string appRoot, string? entryManifest)
    {
        var matches = deployables.Select((d, i) => (d, i)).Where(x => x.d.AppRoot == appRoot).ToList();
        if (matches.Count == 0)
            return -1;
        var exact = matches.FirstOrDefault(x => entryManifest is not null && x.d.ManifestPath == entryManifest);
        return exact.d is not null ? exact.i : matches[0].i;
    }

    private static DeployableUnit BuiltByUserDockerfile(Run run, DeployableUnit deployable, ExplicitDockerfile dockerfile)
    {
        var evidence = ExplicitConfig.Evidence(dockerfile.Path, $"{dockerfile.Path} is a Dockerfile the user wrote, so it builds the app");
        var notApplicable = $"{dockerfile.Path} builds the image, so DeployAt runs no command of its own";
        AskWhenContextInconclusive(run, deployable.AppRoot, dockerfile);

        return deployable with
        {
            Build = deployable.Build with
            {
                Builder = DetectedValue<Builder>.Detected(Builder.UserDockerfile, 1, evidence),
                BuildContext = dockerfile.BuildContext,
                WorkingDirectory = dockerfile.BuildContext,
                InstallCommand = DetectedValue<string>.NotApplicable(notApplicable),
                BuildCommand = DetectedValue<string>.NotApplicable(notApplicable),
                OutputDirectory = DetectedValue<string>.NotApplicable($"{dockerfile.Path} decides what the image holds"),
                DockerfilePath = DetectedValue<string>.Detected(dockerfile.Path, 1, evidence),
            },
            Run = deployable.Run with
            {
                StartCommand = DetectedValue<string>.NotApplicable($"{dockerfile.Path} says how the container starts"),
                Port = dockerfile.Port.Status == DetectionStatus.Detected ? dockerfile.Port : deployable.Run.Port,
                // The user's image has no migrations entrypoint of DeployAt's; that reason no longer holds.
                ReleaseCommand = deployable.Run.ReleaseCommand?.Reason == DotnetMigratesInItsEntrypoint ? null : deployable.Run.ReleaseCommand,
            },
        };
    }

    private static DeployableUnit BuiltByOwnedDockerfile(DeployableUnit deployable, ExplicitDockerfile dockerfile)
    {
        var evidence = ExplicitConfig.Evidence(dockerfile.Path, $"{dockerfile.Path} is DeployAt's own generated Dockerfile");
        return deployable with
        {
            Build = deployable.Build with
            {
                Builder = DetectedValue<Builder>.Detected(Builder.OwnedDockerfile, 1, evidence),
                DockerfilePath = DetectedValue<string>.Detected(dockerfile.Path, 1, evidence),
            },
        };
    }

    /// <summary>A user Dockerfile no detected app accounts for: it deploys as what it most likely is, a server.</summary>
    private static DeployableUnit DockerfileOnly(Run run, ExplicitDockerfile dockerfile, string appRoot, string? manifest)
    {
        var evidence = ExplicitConfig.Evidence(dockerfile.Path,
            $"{dockerfile.Path} is a Dockerfile the user wrote, and no app DeployAt detects accounts for it");
        var notApplicable = $"{dockerfile.Path} builds the image, so DeployAt runs no command of its own";
        AskWhenContextInconclusive(run, appRoot, dockerfile);

        return new DeployableUnit(
            appRoot,
            UnitRole.Server,
            DetectedValue<string>.Detected("docker", DockerfileOnlyConfidence, evidence),
            DetectedValue<string>.NotApplicable($"{dockerfile.Path} chooses its own base image"),
            new DetectedBuild(
                DetectedValue<Builder>.Detected(Builder.UserDockerfile, 1, evidence),
                dockerfile.BuildContext,
                dockerfile.BuildContext,
                DetectedValue<string>.NotApplicable(notApplicable),
                DetectedValue<string>.NotApplicable(notApplicable),
                DetectedValue<string>.NotApplicable($"{dockerfile.Path} decides what the image holds"),
                DetectedValue<string>.Detected(dockerfile.Path, 1, evidence)),
            new DetectedRun(
                DetectedValue<string>.NotApplicable($"{dockerfile.Path} says how the container starts"),
                dockerfile.Port,
                DetectedValue<string>.NotApplicable("DeployAt knows no health endpoint for this image")),
            DockerfileOnlyConfidence,
            manifest);
    }

    private static void AskWhenContextInconclusive(Run run, string appRoot, ExplicitDockerfile dockerfile)
    {
        if (dockerfile.BuildContext.Status != DetectionStatus.Inconclusive)
            return;
        var directory = RepositoryPath.Parent(dockerfile.Path) ?? RepositoryPath.Root;
        Ask(run, SpecOverrideFields.BuildContext, appRoot,
            new[] { directory, RepositoryPath.Root }.Distinct(StringComparer.Ordinal).ToArray(),
            dockerfile.BuildContext.Reason ?? $"where {dockerfile.Path} is built from could not be told");
    }

    /// <summary>
    /// Research §6.1 step 11(b): a build context the plan needs and detection could not decide is a
    /// question, and a result built on it is not one to trust silently.
    /// </summary>
    private static void AskWhereInconclusiveContextsBuild(Run run, IReadOnlyList<DeployableUnit> deployables)
    {
        foreach (var deployable in deployables.Where(d => d.Build.BuildContext.Status == DetectionStatus.Inconclusive))
        {
            var reason = deployable.Build.BuildContext.Reason ?? "where it is built from could not be told";
            run.Reasons.Add($"{Label(deployable.AppRoot)}: {reason}");
            Ask(run, SpecOverrideFields.BuildContext, deployable.AppRoot,
                new[] { deployable.AppRoot, RepositoryPath.Root }.Distinct(StringComparer.Ordinal).ToArray(), reason);
        }
    }

    /// <summary>
    /// Plan item 1.42: a solution choice moves each shared project into that solution's workspace, and a
    /// build context resolved from the workspace moves with it. The mapper records the move; the build
    /// context is only known here, after <see cref="BuildContextResolver"/>, so each shared deployable's
    /// context is resolved again as if it were in that solution's workspace, and recorded when it differs.
    /// </summary>
    /// <remarks>
    /// A .NET project's context is its reference closure widened to restore files, which no solution
    /// changes, so today this records nothing for .NET; it is resolved rather than assumed so that the
    /// day a context does depend on the workspace, the choice carries it.
    /// </remarks>
    private static void AddBuildContextsToSolutionAlternatives(Run run, IReadOnlyList<DeployableUnit> deployables)
    {
        for (var i = 0; i < run.Ambiguities.Count; i++)
        {
            var question = run.Ambiguities[i];
            if (question.Field != SpecOverrideFields.Solution || question.Alternatives is not { } alternatives)
                continue;

            var extended = new Dictionary<string, IReadOnlyList<CandidateValue>>(StringComparer.Ordinal);
            foreach (var (candidate, values) in alternatives)
            {
                var withContexts = values.ToList();
                foreach (var move in values.Where(v => v.Field == CandidateValue.WorkspaceRootField))
                {
                    var deployable = deployables.FirstOrDefault(d => d.AppRoot == move.UnitPath);
                    var unit = run.Map.Units.FirstOrDefault(u => u.AppRoot == move.UnitPath && u.ManifestPath == deployable?.ManifestPath);
                    if (deployable is null || unit is null)
                        continue;
                    var moved = BuildContextResolver.Resolve(unit with { WorkspaceRootPath = move.Value }, run.Map, run.Snapshot).BuildContext;
                    if (moved.Value is { } context && context != deployable.Build.BuildContext.Value)
                        withContexts.Add(new CandidateValue(move.UnitPath, SpecOverrideFields.BuildContext, context,
                            moved.Evidence.FirstOrDefault() ?? move.Evidence));
                }

                extended[candidate] = withContexts;
            }

            run.Ambiguities[i] = question with { Alternatives = extended };
        }
    }

    private static void Ask(Run run, string field, string unitPath, IReadOnlyList<string> candidates, string reason)
    {
        if (run.Ambiguities.Any(a => a.Field == field && a.UnitPath == unitPath))
            return;
        run.Ambiguities.Add(new Ambiguity(field, unitPath, candidates, reason));
    }

    // ---- Plan shape -------------------------------------------------------------------------------

    /// <summary>
    /// The compose file the plan deploys: DeployAt's own, or one at or above every member that could be
    /// read, that builds each member as a service of its own. A compose file that only pulls images (a
    /// dev database beside the apps) is evidence, never the plan (fixture 20); nor is one whose single
    /// <c>build: .</c> sits above both apps, since neither app is a service in it.
    /// </summary>
    private static ExplicitCompose? ComposeCovering(IReadOnlyList<DeployableUnit> members, IReadOnlyList<ExplicitCompose> composeFiles)
    {
        foreach (var compose in composeFiles
                     .OrderBy(c => c.GeneratedByDeployAt ? 0 : 1)
                     .ThenBy(c => c.Path, StringComparer.Ordinal))
        {
            var directory = RepositoryPath.Parent(compose.Path) ?? RepositoryPath.Root;
            var eligible = compose.GeneratedByDeployAt
                           || (!compose.IsInconclusive && members.All(d => RepositoryPath.IsUnder(d.AppRoot, directory)));
            if (!eligible)
                continue;

            var built = compose.Services
                .Where(s => s.BuildContext is { Status: DetectionStatus.Detected, Value: not null })
                .ToList();
            if (EachHasItsOwnService(members, built))
                return compose;
        }

        return null;
    }

    /// <summary>Whether every member can be paired with a different built service that builds it.</summary>
    private static bool EachHasItsOwnService(IReadOnlyList<DeployableUnit> members, IReadOnlyList<ExplicitComposeService> built)
    {
        if (built.Count < members.Count)
            return false;

        // A small bipartite matching (Kuhn's): members and services are a handful each.
        var owner = new int[built.Count];
        Array.Fill(owner, -1);
        for (var m = 0; m < members.Count; m++)
        {
            if (!Assign(m, new bool[built.Count]))
                return false;
        }

        return true;

        bool Assign(int m, bool[] seen)
        {
            for (var s = 0; s < built.Count; s++)
            {
                if (seen[s] || !Builds(built[s], members[m]))
                    continue;
                seen[s] = true;
                if (owner[s] < 0 || Assign(owner[s], seen))
                {
                    owner[s] = m;
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// Whether <paramref name="service"/> builds <paramref name="deployable"/>: its context is the app's
    /// own directory, or its Dockerfile is the app's (a monorepo builds several apps from one root context).
    /// </summary>
    private static bool Builds(ExplicitComposeService service, DeployableUnit deployable)
    {
        if (service.BuildContext.Value == deployable.AppRoot)
            return true;
        if (service.DockerfilePath is not { } dockerfile)
            return false;
        return RepositoryPath.Parent(dockerfile) == deployable.AppRoot
               || (deployable.Build.DockerfilePath.Status == DetectionStatus.Detected
                   && deployable.Build.DockerfilePath.Value == dockerfile);
    }

    // ---- Helpers ----------------------------------------------------------------------------------

    private static bool InHiddenDirectory(string path)
    {
        var segments = path.Split('/');
        return segments.Take(segments.Length - 1).Any(segment => segment.StartsWith('.'));
    }

    private static string Label(string directory) => directory.Length == 0 ? "the repository root" : directory;

    private static string EcosystemName(Ecosystem ecosystem) => ecosystem switch
    {
        Ecosystem.Php => "PHP",
        Ecosystem.DotNet => ".NET",
        Ecosystem.Elixir => "Elixir",
        Ecosystem.Unknown => "unrecognised",
        _ => ecosystem.ToString(),
    };

    /// <summary>What one detection run accumulates.</summary>
    private sealed class Run(RepositorySnapshot snapshot, WorkspaceMapResult map)
    {
        public RepositorySnapshot Snapshot { get; } = snapshot;

        public WorkspaceMapResult Map { get; } = map;

        public List<DeployableUnit> Deployables { get; } = [];

        public List<Ambiguity> Ambiguities { get; } = [];

        public List<string> Reasons { get; } = [];

        /// <summary>Candidate units of an ecosystem no detector covers yet.</summary>
        public List<Unit> Undetectable { get; } = [];

        /// <summary>
        /// Units a detector read and decided do not deploy, by manifest path, with what they are and why
        /// (plan item 1.37).
        /// </summary>
        public Dictionary<string, (UnitKind Kind, string Reason)> NotDeployed { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// Root Procfile commands rewritten to run from the unit they were bound to, by (unit, command),
        /// with how sure the rewrite is; an exact rewrite with an unchanged command is not recorded.
        /// </summary>
        public Dictionary<(string AppRoot, string Command), (DetectionStatus Status, string? Reason)> RebasedStarts { get; } = new();

        /// <summary>PHP detections by manifest path, so a Node unit and its PHP sibling share one answer.</summary>
        public Dictionary<string, PhpUnitDetection> Php { get; } = new(StringComparer.Ordinal);

        /// <summary>Non-web processes declared beside a deployable (plan item 1.23).</summary>
        public List<DeclaredProcess> Processes { get; } = [];
    }
}
