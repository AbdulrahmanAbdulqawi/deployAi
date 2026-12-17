using DeployAI.Api.Services.AppModel;
using DeployAI.Core.AppSpec;
using DeployAI.Core.Deployments;
using DeployAI.Core.Deployments.Generation;
using DeployAI.Core.Detection;
using DeployAI.Core.Providers;
using DeployAI.Infrastructure.Detection;
using DeployAI.Infrastructure.GitHub;

namespace DeployAI.Api.Services.Detection;

/// <summary>Which answer a deployment plan came from.</summary>
public enum PlanDetectionSource
{
    /// <summary>The repository's <see cref="DetectionResult"/>, projected by <see cref="DetectionPlanProjector"/>.</summary>
    Detection,

    /// <summary>
    /// Detection could not read the repository, failed, or saw too little to find anything: no plan,
    /// only why (<see cref="DetectionPlanProjector.Unread"/>). Until plan item 1.43 the legacy classifier
    /// answered here instead, a second reading of the repository that disagreed with the deploy's.
    /// </summary>
    Unread,
}

/// <summary>The wire values of <see cref="PlanDetectionSource"/>.</summary>
public static class PlanDetectionSourceValues
{
    public const string Detection = "detection";
    public const string Unread = "unread";

    public static string ToApiValue(PlanDetectionSource source) => source switch
    {
        PlanDetectionSource.Detection => Detection,
        PlanDetectionSource.Unread => Unread,
        _ => throw new ArgumentOutOfRangeException(nameof(source), source, null),
    };
}

/// <summary>The fields a plan part reports evidence for, by their response keys.</summary>
public static class PlanEvidenceFields
{
    public const string Framework = SpecOverrideFields.Framework;
    public const string BuildContext = SpecOverrideFields.BuildContext;
    public const string OutputDirectory = SpecOverrideFields.OutputDirectory;
    public const string Port = SpecOverrideFields.Port;
    public const string StartCommand = SpecOverrideFields.StartCommand;
}

/// <summary>What detection says about one plan part, beside the part's own keys.</summary>
/// <param name="UnitPath">The unit's app root — the binding key a target stores as <c>detectionUnitPath</c>.</param>
/// <param name="Evidence">Per field, the repository files the value was read from.</param>
public sealed record PlanPartDetection(string UnitPath, IReadOnlyDictionary<string, IReadOnlyList<string>> Evidence);

/// <summary>A deployable detection found that no plan part can deploy yet.</summary>
/// <param name="UnitPath">Its app root.</param>
/// <param name="Role">Its role, lower case (<c>worker</c>, <c>job</c>).</param>
public sealed record UnsupportedDeployable(string UnitPath, string Role);

/// <summary>The additive <c>detection</c> block of the deployment-plan response.</summary>
/// <param name="Source">Whether detection answered, or could not read the repository.</param>
/// <param name="CommitSha">The commit detection read; <c>null</c> when it read none.</param>
/// <param name="Inconclusive">Detection could not see enough of the repository to trust its answer.</param>
/// <param name="Reasons">Why, in words a user can read.</param>
/// <param name="Ambiguities">Every question detection left open, including the one the plan asks.</param>
/// <param name="Unsupported">Deployables the plan cannot deploy yet (workers, jobs), listed rather than dropped.</param>
/// <param name="DeclaredProcesses">
/// The workers and cron jobs the repository declares (plan item 3.26), for the wizard to offer before the
/// project exists; empty when none is declared, and when the repository was not read.
/// </param>
/// <param name="DeclaredDatastores">
/// The databases the repository declares (a compose <c>db: image: mysql:8.4</c>; plan item 3.37), for the
/// wizard to offer to run before the project exists; empty when none is declared, and when the repository
/// was not read.
/// </param>
/// <param name="DeclaredVolumes">
/// The persistent volumes the repository declares for an app it builds (a compose service's named volume, a
/// <c>render.yaml</c> disk; plan item 3.41), each with <see cref="VolumeWarnings.ZeroDowntime"/>; empty when
/// none is declared, and when the repository was not read.
/// </param>
public sealed record PlanDetectionSummary(
    PlanDetectionSource Source,
    string? CommitSha,
    bool Inconclusive,
    IReadOnlyList<string> Reasons,
    IReadOnlyList<Ambiguity> Ambiguities,
    IReadOnlyList<UnsupportedDeployable> Unsupported,
    IReadOnlyList<PlanDeclaredProcess>? DeclaredProcesses = null,
    IReadOnlyList<PlanDeclaredDatastore>? DeclaredDatastores = null,
    IReadOnlyList<PlanDeclaredVolume>? DeclaredVolumes = null)
{
    /// <inheritdoc cref="PlanDetectionSummary" path="/param[@name='DeclaredProcesses']"/>
    public IReadOnlyList<PlanDeclaredProcess> DeclaredProcesses { get; init; } = DeclaredProcesses ?? [];

    /// <inheritdoc cref="PlanDetectionSummary" path="/param[@name='DeclaredDatastores']"/>
    public IReadOnlyList<PlanDeclaredDatastore> DeclaredDatastores { get; init; } = DeclaredDatastores ?? [];

    /// <inheritdoc cref="PlanDetectionSummary" path="/param[@name='DeclaredVolumes']"/>
    public IReadOnlyList<PlanDeclaredVolume> DeclaredVolumes { get; init; } = DeclaredVolumes ?? [];
}

/// <summary>A persistent volume the repository declares, as the deployment plan lists it (plan item 3.41).</summary>
/// <param name="Name">The volume's name (<c>data</c>; a Render disk's <c>name</c>).</param>
/// <param name="MountPath">Where it is mounted in the container.</param>
/// <param name="ServiceName">The compose or Render service that mounts it.</param>
/// <param name="UnitPath">The app root of the unit that service builds; <c>null</c> when its build context does not resolve.</param>
/// <param name="DeclaredIn">The file that declares it.</param>
/// <param name="Warning">Always <see cref="VolumeWarnings.ZeroDowntime"/>.</param>
/// <param name="Note">
/// <see cref="VolumeWarnings.ComposeManaged"/> for a volume in the compose file a Coolify compose plan deploys,
/// which Coolify reads itself; <c>null</c> otherwise.
/// </param>
public sealed record PlanDeclaredVolume(
    string Name,
    string MountPath,
    string ServiceName,
    string? UnitPath,
    string DeclaredIn,
    string Warning,
    string? Note);

/// <summary>A database the repository declares, as the deployment plan lists it (plan item 3.37).</summary>
/// <param name="Name">Its name in the declaring file (the compose service <c>db</c>).</param>
/// <param name="Engine">A <c>DeclaredDatastoreEngines</c> value (<c>mysql</c>).</param>
/// <param name="Version">The image tag (<c>8.4</c>); <c>null</c> when the file names none DeployAt can read.</param>
/// <param name="SourcePath">The file that declares it; sent back as <c>declaredIn</c> to request it.</param>
public sealed record PlanDeclaredDatastore(string Name, string Engine, string? Version, string SourcePath);

/// <summary>A worker or cron job the repository declares, as the deployment plan lists it (plan item 3.26).</summary>
/// <param name="UnitPath">The app root of the unit it runs beside; <c>""</c> is the repository root.</param>
/// <param name="Name">Its name in the declaring file (<c>worker</c>, a Render service name).</param>
/// <param name="Kind">A <c>ServiceKindValues</c> value: <c>worker</c> or <c>cron</c>.</param>
/// <param name="Command">The command it runs, as declared.</param>
/// <param name="Schedule">A cron job's schedule; <c>null</c> for a worker, and for a job declared with none.</param>
/// <param name="DeclaredIn">The file that declares it.</param>
/// <param name="Schedulable">
/// <c>false</c> for a cron job declared with no schedule: the deploy will not record it until its file gives one.
/// </param>
public sealed record PlanDeclaredProcess(
    string UnitPath,
    string Name,
    string Kind,
    string Command,
    string? Schedule,
    string DeclaredIn,
    bool Schedulable);

/// <summary>A deployment plan in the shape the wizard reads, with what detection adds to it.</summary>
/// <param name="Plan">The plan, every field meaning what it meant when the classifier answered.</param>
/// <param name="PartDetections">Detection's answer per part, keyed by the part (by value).</param>
/// <param name="Detection">The additive top-level block.</param>
public sealed record DeploymentPlanProjection(
    DeploymentPlan Plan,
    IReadOnlyDictionary<DeploymentPlanPart, PlanPartDetection> PartDetections,
    PlanDetectionSummary Detection)
{
    /// <summary>Detection's answer for <paramref name="part"/>, or <c>null</c> for a part no unit produced (a database).</summary>
    public PlanPartDetection? DetectionFor(DeploymentPlanPart part) =>
        PartDetections.TryGetValue(part, out var found) ? found : null;
}

/// <summary>
/// The wizard's deployment plan answered from one <see cref="DetectionResult"/> (plan item 1.31, doc 14
/// DD-2) in the shape the legacy classifier answered it: same parts, same keys, same meanings, with
/// each part's unit and evidence beside it. Since plan item 1.43 it is the only answer: a repository
/// detection cannot read is <see cref="Unread"/>, never a second reading by the classifier.
/// </summary>
/// <remarks>
/// <para>
/// The classifier ran two discoveries that each guessed where the app lived, and got five shapes wrong
/// (<c>docs/research/deployat-current-detection.md</c>): D1 a husky <c>package.json</c> made the root a
/// Node server and the .NET API was never looked for; D3 an API under <c>services/</c> was never found;
/// D4 a Turborepo root's <c>turbo start</c> became a server; D17 an Angular workspace published its
/// library; D18 a NestJS API with vitest became a Vite website. Detection already answers each; this
/// only translates its answer, and decides nothing about the repository itself.
/// </para>
/// <para>Pure: no I/O. The database requirement is read by <see cref="DetectionPlanService"/> and passed in.</para>
/// </remarks>
public static class DetectionPlanProjector
{
    /// <summary>
    /// Detection's framework slugs whose legacy value differs, the one place the two vocabularies meet.
    /// The client and <see cref="DeployTargetConfig.Framework"/> consumers (SSR checks, compose shape,
    /// Node vs .NET branches) read the legacy values; a slug not listed passes through unchanged.
    /// <c>null</c> means the classifier reported no framework (a plain <c>index.html</c> site).
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string?> LegacyFrameworks = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
    {
        ["cra"] = "react",
        ["nest"] = "node",
        ["express"] = "node",
        ["fastify"] = "node",
        ["koa"] = "node",
        ["static"] = null,
        // Ecosystem-level fallbacks (no framework DeployAI recognises), named as the summary words them.
        // A framework slug (django, fastapi, flask, axum) is not listed and passes through as itself.
        ["python"] = "python",
        ["go"] = "go",
        ["rust"] = "rust",
    };

    /// <summary>The legacy framework value for a server built from the user's own Dockerfile.</summary>
    private const string DockerFramework = "docker";

    /// <summary>
    /// The legacy framework value for detection's <paramref name="slug"/>. A server the user's own
    /// Dockerfile builds is <c>docker</c>, as the classifier called it: that is what routes it to the
    /// Dockerfile build pack. A website keeps its framework, which the client reads to know it is SSR.
    /// </summary>
    public static string? LegacyFramework(string? slug, UnitRole role, Builder? builder)
    {
        if (role == UnitRole.Server && builder == Builder.UserDockerfile)
            return DockerFramework;
        if (slug is null)
            return null;
        return LegacyFrameworks.TryGetValue(slug, out var legacy) ? legacy : slug;
    }

    /// <summary>
    /// Application units in an ecosystem detection cannot read yet that no
    /// deployable covers. The pipeline names them only when it found nothing else, so an API beside a
    /// Vite site vanished from the plan without a word; listing them here keeps "could not look"
    /// distinct from "found nothing". Which ecosystems are readable is the pipeline's one set, so an
    /// ecosystem a detector learns (Python in 1.37, Go and Rust in 1.40, PHP in 2.8, Ruby in 2.11, Java in 2.13, Elixir in 2.20, Deno in 2.23) stops being reported here with it.
    /// </summary>
    public static IReadOnlyList<Unit> UndetectableApplications(DetectionResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return result.Units
            .Where(u => u.Kind is UnitKind.Application or UnitKind.Unknown
                        && !DetectionPipeline.DetectableEcosystems.Contains(u.Ecosystem)
                        && !u.InExampleDirectory
                        && !result.Deployables.Any(d => SamePath(d.AppRoot, u.AppRoot)))
            .OrderBy(u => u.AppRoot, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Detection found no server, but found an app it cannot read that may be one. Its plan would be a
    /// confident website alone, so the projection asks <see cref="DeployAloneQuestion"/> about each.
    /// </summary>
    public static bool MissesAServerItCannotDetect(DetectionResult result) =>
        UndetectableApplications(result).Count > 0
        && !PlanMembers(result).Any(m => m.Role == UnitRole.Server);

    /// <summary>
    /// Why <paramref name="unit"/> is not in the plan, in words a user can read — the pipeline's own
    /// wording, so a result that already carries it (nothing else found) does not say it twice.
    /// </summary>
    public static string UndetectableReason(Unit unit)
    {
        var name = unit.Ecosystem switch
        {
            Ecosystem.Php => "PHP",
            Ecosystem.Unknown => "unrecognised",
            var other => other.ToString(),
        };
        var where = unit.AppRoot.Length == 0 ? "the repository root" : unit.AppRoot;
        return $"found a {name} app at {where}; DeployAt cannot detect {name} yet";
    }

    /// <summary>
    /// The question for an app detection cannot read beside a plan with no server (plan item 1.43): one
    /// candidate, <c>deploy=false</c> on that app, and the folder picker for a server that lives
    /// elsewhere. <see cref="DetectionOverrides"/> already treats <c>deploy=false</c> on a present,
    /// non-deployable unit as settled, so the answer is stored and the next detection does not ask.
    /// </summary>
    /// <remarks>
    /// The classifier answered this shape before, with a plan read a different way from the deploy's;
    /// the website alone with nothing said was the other wrong answer. Asking is the only one that is
    /// not a guess.
    /// </remarks>
    public static Ambiguity DeployAloneQuestion(Unit unit)
    {
        ArgumentNullException.ThrowIfNull(unit);
        return new Ambiguity(
            SpecOverrideFields.Deploy,
            RepositoryPath.Normalize(unit.AppRoot) ?? unit.AppRoot,
            [SpecOverrideFields.DeployFalse],
            $"{UndetectableReason(unit)}. Deploy the website alone, or pick the server's folder if it is somewhere else.");
    }

    /// <summary>
    /// The plan for a repository detection could not read, failed on, or saw too little of to find
    /// anything (plan item 1.43): no parts, and the reason. The classifier used to answer here with a
    /// plan of its own, read a different way from what the deploy then did; "could not look" is now
    /// said as itself.
    /// </summary>
    public static DeploymentPlanProjection Unread(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return new DeploymentPlanProjection(
            new DeploymentPlan([], "low", "DeployAt could not read this repository, so it has no plan for it yet."),
            new Dictionary<DeploymentPlanPart, PlanPartDetection>(),
            new PlanDetectionSummary(PlanDetectionSource.Unread, null, true, [reason], [], []));
    }

    /// <summary>
    /// The deployables the plan is built from — what <see cref="DetectionPlan.Members"/> keeps, with the
    /// units the user chose to deploy. The one answer both the projection and the database read use, so
    /// they cannot disagree on which server the database belongs to.
    /// </summary>
    public static IReadOnlyList<DeployableUnit> PlanMembers(DetectionResult result) =>
        DetectionPlan.Members(result.Deployables, result.Units, ChosenByUser(result));

    /// <summary>
    /// The server the plan shows (the most confident, then the first in path order), or the unit whose
    /// role is the open question, whose answer "server" carries the database. <c>null</c> when neither.
    /// </summary>
    public static DeployableUnit? PlannedServer(DetectionResult result)
    {
        var members = PlanMembers(result);
        return PickOnePerRole(members.Where(m => m.Role == UnitRole.Server).Select(m => (m, m.Role)))
                   .Select(c => c.Unit)
                   .FirstOrDefault()
               ?? members.FirstOrDefault(d => result.Ambiguities.Any(a =>
                   a.Field == SpecOverrideFields.Role && SamePath(a.UnitPath, d.AppRoot)));
    }

    /// <summary>
    /// The unit whose code is read for the databases the app needs: the planned server, or, when the plan
    /// has none, its website if that renders on a server (<see cref="DatastoreOwner"/>). The Next.js test
    /// app's API routes use Postgres and Redis and its plan had no server, so nothing was read (2026-12-15).
    /// </summary>
    public static DeployableUnit? PlannedDatastoreOwner(DetectionResult result)
    {
        if (PlannedServer(result) is { } server)
            return server;

        var members = PlanMembers(result);
        return PickOnePerRole(members.Where(m => m.Role == UnitRole.Website).Select(m => (m, m.Role)))
            .Select(c => c.Unit)
            .FirstOrDefault(RendersOnServer);
    }

    /// <summary>A website unit whose build is a server that renders pages per request.</summary>
    public static bool RendersOnServer(DeployableUnit unit) =>
        SsrFrontendFrameworks.RendersOnServer(
            LegacyFramework(FrameworkSlug(unit, UnitRole.Website), UnitRole.Website, unit.Build.Builder.Value),
            Settled(unit.Run.StartCommand));

    /// <summary>Projects <paramref name="result"/> onto the deployment plan.</summary>
    /// <param name="result">Detection at the scanned commit.</param>
    /// <param name="database">The server's database requirement, or <c>null</c> when there is no server to ask about.</param>
    /// <param name="preferCoolify">Coolify is the default target; <c>false</c> is the legacy Vercel/Railway opt-in.</param>
    public static DeploymentPlanProjection Project(DetectionResult result, DatabaseRequirementProfile? database, bool preferCoolify)
    {
        ArgumentNullException.ThrowIfNull(result);

        var details = new Dictionary<DeploymentPlanPart, PlanPartDetection>();
        var members = PlanMembers(result);
        var undetectable = UndetectableApplications(result);
        var unsupported = result.Deployables
            .Where(d => d.Role is not (UnitRole.Website or UnitRole.Server))
            .Select(d => new UnsupportedDeployable(d.AppRoot, d.Role.ToString().ToLowerInvariant()))
            // An app detection cannot read may well be a server; it is listed as one, never left out.
            .Concat(undetectable.Select(u => new UnsupportedDeployable(u.AppRoot, DeploymentPartRoles.Server)))
            .ToList();
        var reasons = result.InconclusiveReasons
            .Concat(undetectable.Select(UndetectableReason))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        // A server detection cannot read beside a plan with none: ask, rather than plan the website alone
        // as though nothing else were there.
        var ambiguities = MissesAServerItCannotDetect(result)
            ? result.Ambiguities.Concat(undetectable.Select(DeployAloneQuestion)).ToList()
            : result.Ambiguities;
        var summary = new PlanDetectionSummary(
            PlanDetectionSource.Detection,
            result.CommitSha,
            result.IsInconclusive,
            reasons,
            ambiguities,
            unsupported,
            DeclaredProcesses(result),
            DeclaredDatastores(result),
            DeclaredVolumes(result));

        DeploymentPlanPart ToPart(DeployableUnit unit, UnitRole role)
        {
            var part = role == UnitRole.Website ? WebsitePart(unit, preferCoolify) : ServerPart(result, unit, preferCoolify);
            details[part] = new PlanPartDetection(unit.AppRoot, EvidenceFor(unit));
            return part;
        }

        IReadOnlyList<DeploymentPlanPart> Parts(IEnumerable<(DeployableUnit Unit, UnitRole Role)> picked)
        {
            var chosen = picked.ToList();
            var parts = chosen
                .OrderBy(c => c.Role == UnitRole.Website ? 0 : 1)
                .Select(c => ToPart(c.Unit, c.Role))
                .ToList();
            // The app's server carries its databases; with none, a website that renders on a server is it.
            var ownsData = chosen.Any(c => c.Role == UnitRole.Server)
                           || chosen.Any(c => c.Role == UnitRole.Website && RendersOnServer(c.Unit));
            if (ownsData && database is not null)
                parts.AddRange(DatabaseParts(database, preferCoolify));
            return parts;
        }

        if (members.Count == 0)
            return new DeploymentPlanProjection(DeploymentPlanShapes.BuildLowConfidencePlan(preferCoolify), details, summary);

        // A unit detection could not tell the role of: one option per role, each the whole plan with
        // that answer in it, because answering replaces the wizard's parts with the option's.
        if (RoleQuestion(result, members) is { } asked)
        {
            var others = PickOnePerRole(members.Where(m => !ReferenceEquals(m, asked)).Select(m => (m, m.Role)));
            var plan = DeploymentPlanShapes.BuildRoleQuestionPlan(
                Parts(PickOnePerRole(others.Append((asked, UnitRole.Website)), preferred: asked)),
                Parts(PickOnePerRole(others.Append((asked, UnitRole.Server)), preferred: asked)));
            return new DeploymentPlanProjection(plan, details, summary);
        }

        // A website and a server in one directory: DeployAt cannot deploy one directory as two parts,
        // so it is the classifier's same-root question, each answer one of the two.
        var sameRoot = members
            .GroupBy(m => m.AppRoot, StringComparer.Ordinal)
            .FirstOrDefault(g => g.Any(m => m.Role == UnitRole.Website) && g.Any(m => m.Role == UnitRole.Server));
        if (sameRoot is not null)
        {
            var website = sameRoot.First(m => m.Role == UnitRole.Website);
            var server = sameRoot.First(m => m.Role == UnitRole.Server);
            var others = PickOnePerRole(members.Where(m => m.AppRoot != sameRoot.Key).Select(m => (m, m.Role)));
            var plan = DeploymentPlanShapes.BuildRoleQuestionPlan(
                Parts(PickOnePerRole(others.Append((website, UnitRole.Website)), preferred: website)),
                Parts(PickOnePerRole(others.Append((server, UnitRole.Server)), preferred: server)));
            return new DeploymentPlanProjection(plan, details, summary);
        }

        var picked = PickOnePerRole(members.Select(m => (m, m.Role)));
        // The server serves its own SPA (DetectionPlan.ServesOwnWebsite): another website is another app.
        if (picked.FirstOrDefault(c => c.Role == UnitRole.Server).Unit is { } plannedServer
            && DetectionPlan.ServesOwnWebsite(plannedServer, result.Units)
            && !picked.Any(c => c.Role == UnitRole.Website && ChosenByUser(result).Contains(c.Unit.AppRoot)))
            picked = picked.Where(c => c.Role != UnitRole.Website).ToList();
        var finalParts = Parts(picked);
        var websitePart = finalParts.FirstOrDefault(p => p.Role == DeploymentPartRoles.Website);
        var serverPart = finalParts.FirstOrDefault(p => p.Role == DeploymentPartRoles.Server);
        var hasWebsite = websitePart is not null;
        var hasServer = serverPart is not null;
        var plainSummary = DeploymentPlanShapes.BuildPlainSummary(
            websitePart?.Framework,
            serverPart?.Framework,
            serverPart?.DockerfilePath,
            database ?? new DatabaseRequirementProfile(false, false, []),
            hasWebsite,
            hasServer,
            preferCoolify);
        var confident = !result.IsInconclusive && result.Ambiguities.Count == 0 && undetectable.Count == 0;

        // The shape is decided here, once, and travels on the parts: every later reader (readiness,
        // setup, templates) asks the parts, not the frameworks, so it cannot decide differently.
        var planKind = PlanKind(result, finalParts, hasWebsite, hasServer, preferCoolify);
        if (planKind == DeploymentPlanKind.CoolifyCompose)
        {
            finalParts = finalParts
                .Select(part => part.Role is DeploymentPartRoles.Website or DeploymentPartRoles.Server
                    ? part with { ComposeFileLocation = ComposeGenerator.ComposeFileName }
                    : part)
                .ToList();
        }

        return new DeploymentPlanProjection(
            new DeploymentPlan(
                finalParts,
                confident ? "high" : "low",
                plainSummary,
                PlanKind: planKind),
            details,
            summary);
    }

    /// <summary>
    /// The datastores the repository declares, as detection read them (plan item 3.37). A result with no
    /// datastore list came from a pipeline that never looked; it lists none, and the first deploy's sync
    /// says it was not checked.
    /// </summary>
    public static IReadOnlyList<PlanDeclaredDatastore> DeclaredDatastores(DetectionResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return result.Datastores is null
            ? []
            : result.Datastores.Select(d => new PlanDeclaredDatastore(d.Name, d.Engine, d.Version, d.SourcePath)).ToList();
    }

    /// <summary>
    /// The persistent volumes the repository declares, as the plan lists them (plan item 3.41), each with the
    /// zero-downtime warning. A volume in the compose file a Coolify compose plan deploys is Coolify's to
    /// create from that file, and says so; DeployAt adding it again would mount it twice. A result with no
    /// volume list came from a pipeline that never looked (before version 16), and lists none.
    /// </summary>
    public static IReadOnlyList<PlanDeclaredVolume> DeclaredVolumes(DetectionResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.Volumes is null)
            return [];

        var composeManaged = result.PlanShape == DeploymentPlanKind.CoolifyCompose ? result.ComposePath : null;
        return result.Volumes
            .Select(v => new PlanDeclaredVolume(v.Name, v.MountPath, v.ServiceName, v.UnitPath, v.SourcePath,
                VolumeWarnings.ZeroDowntime,
                composeManaged is not null && v.SourcePath == composeManaged ? VolumeWarnings.ComposeManaged : null))
            .ToList();
    }

    /// <summary>
    /// The workers and cron jobs the repository declares, as the plan offers them (plan item 3.26). The
    /// same filter the app model adopts by (<c>AppModelService</c>): a declaration at the explicit-config
    /// tier or above, so a Go binary whose role is only inferred from its directory is never offered to
    /// run. A job declared with no schedule is listed as not schedulable rather than dropped — the user
    /// sees why it will not run instead of not seeing it at all.
    /// </summary>
    /// <remarks>
    /// A result with no process list came from a pipeline that never looked; it lists none, and the
    /// first deploy's sync says it was not checked.
    /// </remarks>
    public static IReadOnlyList<PlanDeclaredProcess> DeclaredProcesses(DetectionResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.Processes is null)
            return [];

        var listed = new List<PlanDeclaredProcess>();
        foreach (var process in result.Processes)
        {
            var declaredIn = process.Evidence
                .Where(e => e.Tier >= EvidenceTiers.ExplicitConfig)
                .Select(e => e.Path)
                .FirstOrDefault();
            if (declaredIn is null || process.Role is not (UnitRole.Worker or UnitRole.Job))
                continue;

            var schedule = process.Role == UnitRole.Job
                           && process.Schedule is { Status: DetectionStatus.Detected, Value: { } value }
                           && !string.IsNullOrWhiteSpace(value)
                ? value
                : null;
            listed.Add(new PlanDeclaredProcess(
                process.UnitPath ?? string.Empty,
                process.Name,
                ServiceKindValues.ToValue(process.Role == UnitRole.Job ? ServiceKind.Cron : ServiceKind.Worker),
                process.Command,
                schedule,
                declaredIn,
                Schedulable: process.Role == UnitRole.Worker || schedule is not null));
        }

        return listed
            .OrderBy(p => p.UnitPath, StringComparer.Ordinal)
            .ThenBy(p => p.Name, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Detection's shape where it is the deploy's own answer (one app, or a compose file the repository
    /// already has). A full-stack pair goes through the classifier's rule, which makes a pair the
    /// generated compose templates cover single-origin compose by default; that default is what the
    /// wizard offered before, and detection's <c>coolify-fullstack</c> only says no compose file exists.
    /// </summary>
    private static DeploymentPlanKind PlanKind(
        DetectionResult result, IReadOnlyList<DeploymentPlanPart> parts, bool hasWebsite, bool hasServer, bool preferCoolify)
    {
        if (preferCoolify && result.PlanShape is DeploymentPlanKind.CoolifySingle or DeploymentPlanKind.CoolifyCompose)
            return result.PlanShape.Value;
        return DeploymentPlanShapes.ResolvePlanKind(parts, hasWebsite, hasServer, preferCoolify);
    }

    internal static IReadOnlySet<string> ChosenByUser(DetectionResult result) =>
        result.OverridesApplied
            .Where(o => o.Field == SpecOverrideFields.Deploy
                        && string.Equals(o.Value?.Trim(), SpecOverrideFields.DeployTrue, StringComparison.OrdinalIgnoreCase))
            .Select(o => RepositoryPath.Normalize(o.UnitPath) ?? o.UnitPath)
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>The first plan member whose role detection asked the user about, between website and server.</summary>
    private static DeployableUnit? RoleQuestion(DetectionResult result, IReadOnlyList<DeployableUnit> members)
    {
        foreach (var ambiguity in result.Ambiguities.Where(a => a.Field == SpecOverrideFields.Role))
        {
            var offersBoth = ambiguity.Candidates.Any(c => DeploymentPartRoles.Is(c, DeploymentPartRoles.Website))
                             && ambiguity.Candidates.Any(c => DeploymentPartRoles.Is(c, DeploymentPartRoles.Server));
            var unit = members.FirstOrDefault(m => SamePath(m.AppRoot, ambiguity.UnitPath));
            if (offersBoth && unit is not null)
                return unit;
        }

        return null;
    }

    /// <summary>
    /// At most one website and one server, in the shape the legacy plan has. Where detection found two
    /// of a role it asked which (an ambiguity in the additive block, and low confidence); until then the
    /// part shown is the most confident, then the first in path order, or <paramref name="preferred"/>.
    /// </summary>
    private static List<(DeployableUnit Unit, UnitRole Role)> PickOnePerRole(
        IEnumerable<(DeployableUnit Unit, UnitRole Role)> candidates, DeployableUnit? preferred = null) =>
        candidates
            .GroupBy(c => c.Role)
            .Select(g => g
                .OrderByDescending(c => ReferenceEquals(c.Unit, preferred))
                .ThenByDescending(c => c.Unit.NamedByDeployConfig)
                .ThenByDescending(c => c.Unit.Confidence)
                .First())
            .ToList();

    /// <summary>
    /// A website unit as a legacy plan part. Also the <c>build-profile</c> endpoint's answer for a folder
    /// (plan item 1.35), so the wizard's per-folder profile and the plan's part are one translation.
    /// </summary>
    internal static DeploymentPlanPart WebsitePart(DeployableUnit unit, bool preferCoolify)
    {
        var root = RepositoryPath.Normalize(unit.AppRoot) ?? unit.AppRoot;
        return new DeploymentPlanPart(
            DeploymentPartRoles.Website,
            preferCoolify ? ProviderNameValues.Coolify : ProviderNameValues.Vercel,
            RootDirectory: root,
            BuildCommand: Settled(unit.Build.BuildCommand),
            InstallCommand: Settled(unit.Build.InstallCommand),
            OutputDirectory: RelativeTo(Settled(unit.Build.OutputDirectory), root),
            Framework: LegacyFramework(FrameworkSlug(unit, UnitRole.Website), UnitRole.Website, unit.Build.Builder.Value),
            DockerfilePath: RelativeTo(Settled(unit.Build.DockerfilePath), root));
    }

    /// <summary>
    /// A server unit as a legacy plan part. Also the <c>server-build-profile</c> endpoint's answer for a
    /// folder (plan item 1.35).
    /// </summary>
    internal static DeploymentPlanPart ServerPart(DetectionResult result, DeployableUnit unit, bool preferCoolify)
    {
        var appRoot = RepositoryPath.Normalize(unit.AppRoot) ?? unit.AppRoot;
        var context = unit.Build.BuildContext;
        // The build context, not the app root, when detection settled it: a .NET API referencing a
        // sibling library builds from their common parent, and the legacy part's root was always where
        // the build runs, with the app's own directory in ServiceDirectory.
        var root = context.Status is DetectionStatus.Detected or DetectionStatus.UserSet
                   && RepositoryPath.Normalize(context.Value) is { } settled
            ? settled
            : appRoot;
        var framework = LegacyFramework(FrameworkSlug(unit, UnitRole.Server) ?? EcosystemFramework(result, unit), UnitRole.Server, unit.Build.Builder.Value);
        var dockerfile = RelativeTo(Settled(unit.Build.DockerfilePath), root);

        return new DeploymentPlanPart(
            DeploymentPartRoles.Server,
            DeploymentPlanShapes.ShouldUseCoolifyForServer(framework, dockerfile, preferCoolify)
                ? ProviderNameValues.Coolify
                : ProviderNameValues.Railway,
            RootDirectory: root,
            ServiceDirectory: appRoot,
            BuildCommand: Settled(unit.Build.BuildCommand),
            InstallCommand: Settled(unit.Build.InstallCommand),
            StartCommand: Settled(unit.Run.StartCommand),
            Framework: framework,
            DockerfilePath: dockerfile);
    }

    /// <summary>
    /// The unit's framework, unless its role was the question: a slug detected for one role is no
    /// answer for the other (an Express API asked about as "pages" is not an Express website).
    /// </summary>
    private static string? FrameworkSlug(DeployableUnit unit, UnitRole role) =>
        unit.Role == role ? Settled(unit.Framework) : null;

    /// <summary>For a server with no settled framework, what the classifier would have called it from its manifest.</summary>
    private static string? EcosystemFramework(DetectionResult result, DeployableUnit unit)
    {
        var owner = result.Units.FirstOrDefault(u => SamePath(u.AppRoot, unit.AppRoot)
                                                     && (unit.ManifestPath is null || u.ManifestPath == unit.ManifestPath));
        return owner?.Ecosystem switch
        {
            Ecosystem.Node => "node",
            Ecosystem.DotNet => "dotnet",
            Ecosystem.Python => "python",
            Ecosystem.Go => "go",
            Ecosystem.Rust => "rust",
            _ => null,
        };
    }

    private static IEnumerable<DeploymentPlanPart> DatabaseParts(DatabaseRequirementProfile database, bool preferCoolify)
    {
        var provider = preferCoolify ? ProviderNameValues.Coolify : ProviderNameValues.Railway;
        if (database.RequiresPostgres)
            yield return new DeploymentPlanPart(DeploymentPartRoles.Database, provider, DatabaseEngine: "postgres");
        if (database.RequiresRedis)
            yield return new DeploymentPlanPart(DeploymentPartRoles.Database, provider, DatabaseEngine: "redis");
    }

    /// <summary>
    /// Per field (<see cref="PlanEvidenceFields"/>), the repository files the unit's value was read
    /// from. Public so the scan endpoints answer with the same evidence the plan does: the settings
    /// panel's re-detect could otherwise only state a folder, never why (plan item 1.38).
    /// </summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> EvidenceFor(DeployableUnit unit)
    {
        var evidence = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        void Add<T>(string field, DetectedValue<T> value)
        {
            var paths = (value.Evidence ?? []).Select(e => e.Path).Distinct(StringComparer.Ordinal).ToList();
            if (paths.Count > 0)
                evidence[field] = paths;
        }

        Add(PlanEvidenceFields.Framework, unit.Framework);
        Add(PlanEvidenceFields.BuildContext, unit.Build.BuildContext);
        Add(PlanEvidenceFields.OutputDirectory, unit.Build.OutputDirectory);
        Add(PlanEvidenceFields.Port, unit.Run.Port);
        Add(PlanEvidenceFields.StartCommand, unit.Run.StartCommand);
        return evidence;
    }

    /// <summary>The value, unless detection could not settle it or it does not apply.</summary>
    private static string? Settled(DetectedValue<string> value) =>
        value.Status is DetectionStatus.Inconclusive or DetectionStatus.NotApplicable || string.IsNullOrWhiteSpace(value.Value)
            ? null
            : value.Value;

    /// <summary>
    /// <paramref name="path"/> from <paramref name="root"/>, as the legacy part said its output and
    /// Dockerfile paths (D17: detection's own paths are from the repository root). A path outside the
    /// root is kept as detection said it rather than dropped.
    /// </summary>
    private static string? RelativeTo(string? path, string root) =>
        path is null ? null : RepositoryPath.RelativeTo(path, root) is { Length: > 0 } relative ? relative : path;

    private static bool SamePath(string a, string b) =>
        string.Equals(RepositoryPath.Normalize(a) ?? a, RepositoryPath.Normalize(b) ?? b, StringComparison.Ordinal);
}
