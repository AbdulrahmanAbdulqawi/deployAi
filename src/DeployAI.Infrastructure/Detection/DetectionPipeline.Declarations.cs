using System.Globalization;
using System.Text.RegularExpressions;
using DeployAI.Core.Deployments.Generation;
using DeployAI.Core.Detection;
using DeployAI.Infrastructure.Detection.Explicit;

namespace DeployAI.Infrastructure.Detection;

/// <summary>
/// The explicit-config tier, applied (plan item 1.23; research §6.1 steps 2 and 11(c)): what a Procfile,
/// <c>render.yaml</c>, <c>railway.json</c>/<c>railway.toml</c> or <c>deployat.json</c> says about how a
/// unit builds and runs replaces what detection inferred, and two of them disagreeing is a question,
/// never a silent pick.
/// </summary>
/// <remarks>
/// <para>
/// An app that already says how it runs should not have that guessed again: fixture 35's Procfile names
/// <c>node server.js</c> and a <c>prisma migrate deploy</c> release step, and without this tier the
/// first was replaced by <c>npm run start</c> and the second was dropped, so the schema was never
/// migrated on deploy.
/// </para>
/// <para>
/// Precedence, most specific first: <c>deployat.json</c>, then Railway's file, then <c>render.yaml</c>,
/// then a Procfile. The first source to set a field supplies its value; a later one that sets it to
/// something else raises an <see cref="Ambiguity"/> naming both files, with the first value applied
/// provisionally.
/// </para>
/// <para>
/// A Procfile's <c>web</c> and a Render <c>web</c> service mean "an HTTP process", not "a server rather
/// than a website": an SSR site is deployed as both. So only a role that actually distinguishes the two
/// — any role in <c>deployat.json</c>, Render's <c>static</c> — is held against the detected one;
/// the others only raise the confidence of a role they agree with.
/// </para>
/// <para>
/// A worker or cron declaration is a <see cref="DeclaredProcess"/> only beside a declared HTTP process
/// at the same unit (a Procfile's <c>worker:</c> next to its <c>web:</c>). Alone, it says what the unit
/// itself is, and disagreeing with a detected server is a role question like any other.
/// </para>
/// </remarks>
public sealed partial class DetectionPipeline
{
    /// <summary>The reason on every deployable no declaration gives a release command.</summary>
    internal const string NoReleaseCommand = "nothing in the repository declares a release command";

    private static void ApplyDeclarations(
        Run run,
        IReadOnlyList<ExplicitServiceDeclaration> declarations,
        IReadOnlyList<ExplicitDockerfile> dockerfiles)
    {
        var applying = new Dictionary<int, List<ExplicitServiceDeclaration>>();
        foreach (var declaration in declarations.Select(d => BindProcfileProcess(run, RebaseToRailwayServiceRoot(run, d))))
        {
            var appRoot = RepositoryPath.Normalize(declaration.AppRoot) ?? declaration.AppRoot;
            var what = $"{declaration.SourcePath} declares {ServiceLabel(declaration)} in {Label(appRoot)}";

            // Fixture 32's rule: a path the listing could not see is "could not look", never "missing".
            switch (ExplicitConfig.Presence(run.Snapshot, appRoot))
            {
                case PathPresence.Missing:
                    AskWhereItIsFor(run, appRoot, DeployableRoots(run.Deployables, RepositoryPath.Root),
                        $"{what}, which is not in the repository at this commit, so it is not applied");
                    continue;
                case PathPresence.CouldNotLook:
                    run.Reasons.Add(
                        $"{what}, inside {ExplicitConfig.UnseenRegion(run.Snapshot, appRoot)}, which the repository listing could not see, so it is not applied");
                    continue;
            }

            var target = DeclarationTarget(run.Deployables, declaration, appRoot);
            if (target < 0)
            {
                var candidates = DeployableRoots(run.Deployables, appRoot);
                if (candidates.Count > 1)
                    AskWhereItIsFor(run, appRoot, candidates,
                        $"{what}, which holds no app of its own; it could be for {string.Join(" or ", candidates.Select(Label))}, so it is not applied");
                else if (!run.Map.Units.Any(u => u.AppRoot == appRoot))
                    // Nothing there and nothing under it: the question offers every app in the repository,
                    // since one with no candidates could never be answered (review of 1.23: docs/Procfile).
                    AskWhereItIsFor(run, appRoot, DeployableRoots(run.Deployables, RepositoryPath.Root),
                        $"{what}, but DeployAt found no app there, so it is not applied");

                // Otherwise a unit is there that does not deploy (a library, or an ecosystem DeployAt
                // cannot detect yet, which already has its own reason): the declaration is evidence only.
                continue;
            }

            if (!applying.TryGetValue(target, out var list))
                applying[target] = list = [];
            list.Add(declaration);
        }

        foreach (var (index, list) in applying.ToList())
        {
            // A worker or cron job beside a declared HTTP process shares its app root; as a second
            // deployable it would make DetectionUnitBinding ambiguous, so it is recorded and becomes a
            // service in Phase 3. With no HTTP process declared for the unit it is beside nothing: it
            // stays with the unit's own declarations, where its role is held against the detected one.
            // Review of 1.23: recording it regardless left a deployat.json "worker" and Render's
            // web-in-api/ + worker-in-worker/ layout deploying as HTTP servers with no question asked.
            if (!list.Any(DeclaresHttpProcess))
                continue;

            var deployable = run.Deployables[index];
            foreach (var declaration in list.Where(IsBackgroundProcess))
            {
                if (declaration.StartCommand is { } command)
                {
                    var name = declaration.Name ?? RoleText(declaration.Role!.Value);
                    run.Processes.Add(new DeclaredProcess(
                        deployable.AppRoot,
                        name,
                        declaration.Role!.Value,
                        command,
                        declaration.Evidence.ToArray(),
                        DeclaredSchedule(declaration, name)));
                }
            }

            applying[index] = list.Where(d => !IsBackgroundProcess(d)).ToList();
        }

        foreach (var (index, list) in applying)
        {
            var ordered = list
                .OrderBy(d => Precedence(d.Source))
                .ThenBy(d => d.SourcePath, StringComparer.Ordinal)
                .ToList();
            var applied = ApplyDeclared(run, run.Deployables[index], ordered, dockerfiles);
            // A file that chose this unit by its Dockerfile out of several says it is the one the repository
            // deploys. Confidence cannot say so: the iDaara repository's three .NET web projects were all
            // detected at 1, and "which server?" was asked after its railway.toml had answered it.
            if (ordered.Any(d => NamesByDockerfile(d, applied)))
                applied = applied with { NamedByDeployConfig = true };
            run.Deployables[index] = applied;
        }

        for (var i = 0; i < run.Deployables.Count; i++)
        {
            if (run.Deployables[i].Run.ReleaseCommand is null)
                run.Deployables[i] = run.Deployables[i] with
                {
                    Run = run.Deployables[i].Run with { ReleaseCommand = DetectedValue<string>.NotApplicable(NoReleaseCommand) },
                };
        }
    }

    private static readonly Regex CdInto = new(
        @"(?<lead>^|&&|;)\s*cd\s+(?<dir>\S+)\s*&&", RegexOptions.CultureInvariant);

    private static readonly Regex DirectoryFlag = new(
        @"--(?<flag>app-dir|chdir)(?<sep>=|\s+)(?<dir>\S+)", RegexOptions.CultureInvariant);

    private static readonly Regex ModulePath = new(@"^[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)+$", RegexOptions.CultureInvariant);

    /// <summary>
    /// Where a root Procfile process was moved, and the command rewritten to run from that app's own
    /// folder. <see cref="DetectionStatus.Detected"/> when the rewrite is exact (a <c>cd</c> or a
    /// directory flag rebased); <see cref="DetectionStatus.Defaulted"/> when a module path lost its
    /// directory prefix; <see cref="DetectionStatus.Inconclusive"/> when it could not be rewritten.
    /// </summary>
    private sealed record ProcfileBinding(string AppRoot, string Command, DetectionStatus Status, string? Reason, IReadOnlyList<Evidence> Evidence);

    /// <summary>
    /// A Procfile process above several apps (fixture 15: a root Procfile for <c>services/api</c> and
    /// <c>services/worker</c>), moved to the app its command names — <c>cd services/api &amp;&amp;</c>,
    /// <c>--app-dir</c>/<c>--chdir services/api</c>, or a module path such as <c>services.worker.tasks</c>
    /// read as a directory. One that names no app, or more than one, is left where it is, and
    /// <see cref="ApplyDeclarations"/> asks which app it is for: binding it to the first would start the
    /// worker's command in the API's container with nobody told.
    /// </summary>
    /// <remarks>
    /// The command is rewritten to run from the app's folder, because that is where the app is built and
    /// started. Review of 1.37: moved verbatim, <c>cd services/api &amp;&amp; uvicorn …</c> was applied as
    /// Detected to a container whose working directory was already <c>services/api</c>, where the
    /// <c>cd</c> fails; <c>--chdir services/api</c> pointed at nothing; and <c>services.worker.tasks</c>
    /// could not be imported — every pattern that bound a process was the one that broke it, and fixture
    /// 15 would have crash-looped on deploy while reporting nothing to ask.
    /// </remarks>
    /// <summary>
    /// A Railway file's <c>dockerfilePath</c> is relative to the service's root directory, which is set in
    /// Railway's dashboard and is not in the repository: the reader takes the file's own folder, which is
    /// right only when the file sits in that root. When the path is missing from the file's folder but
    /// present under exactly one folder below it that is or holds an app, that folder is the service root:
    /// the declaration is moved there, building with that Dockerfile from that folder, as Railway does.
    /// </summary>
    /// <remarks>
    /// The YemeniCommunity repository (2026-12-17): a root <c>railway.json</c> naming
    /// <c>YemeniCommunity.Api/Dockerfile</c>, which exists only as <c>backend/YemeniCommunity.Api/Dockerfile</c>,
    /// and both Dockerfiles copy paths relative to <c>backend/</c>. DeployAt looked for the file at the root,
    /// found nothing, and asked which of three folders the file was for — as a start command, so the
    /// folder picked would have been run as the container's command. A path that fits under two folders is
    /// still asked: which of them Railway was pointed at is not in the repository.
    /// </remarks>
    private static ExplicitServiceDeclaration RebaseToRailwayServiceRoot(Run run, ExplicitServiceDeclaration declaration)
    {
        if (declaration.Source != ExplicitSource.RailwayConfig
            || RepositoryPath.Normalize(declaration.DockerfilePath) is not { } declared
            || ExplicitConfig.Presence(run.Snapshot, declared) != PathPresence.Missing)
            return declaration;

        var fileRoot = RepositoryPath.Normalize(declaration.AppRoot) ?? declaration.AppRoot;
        if (fileRoot.Length > 0 && !RepositoryPath.IsUnder(declared, fileRoot))
            return declaration;
        var relative = fileRoot.Length == 0 ? declared : declared[(fileRoot.Length + 1)..];

        // Every folder strictly below the file's that is an app or holds one: where a service root can be.
        var roots = run.Deployables
            .Select(d => d.AppRoot)
            .Where(root => root != fileRoot && RepositoryPath.IsUnder(root, fileRoot))
            .SelectMany(root => FoldersFrom(fileRoot, root))
            .Distinct(StringComparer.Ordinal)
            .Where(root => RepositoryPath.Combine(root, relative) is { } candidate
                           && ExplicitConfig.Presence(run.Snapshot, candidate) == PathPresence.Exists)
            .ToList();
        if (roots.Count != 1)
            return declaration;

        var serviceRoot = roots[0];
        var dockerfile = RepositoryPath.Combine(serviceRoot, relative)!;
        var template = declaration.Evidence.FirstOrDefault();
        var moved = new Evidence(
            declaration.SourcePath,
            $"build.dockerfilePath {relative} is not in {Label(fileRoot)} but is {dockerfile}: {Label(serviceRoot)} is the Railway service's root, so the image builds there",
            template?.Detector ?? "platform-config",
            template?.Tier ?? 1);
        return declaration with
        {
            AppRoot = serviceRoot,
            DockerfilePath = dockerfile,
            DockerContext = declaration.DockerContext ?? serviceRoot,
            Evidence = [.. declaration.Evidence, moved],
        };
    }

    /// <summary>The folders from just below <paramref name="top"/> down to <paramref name="root"/>, inclusive.</summary>
    private static IEnumerable<string> FoldersFrom(string top, string root)
    {
        var rest = top.Length == 0 ? root : root[(top.Length + 1)..];
        var parts = rest.Split('/');
        for (var i = 1; i <= parts.Length; i++)
            yield return RepositoryPath.Combine(top, string.Join('/', parts[..i]))!;
    }

    private static ExplicitServiceDeclaration BindProcfileProcess(Run run, ExplicitServiceDeclaration declaration)
    {
        // A render.yaml service with no rootDir runs from the file's folder, as a Procfile process does, and
        // names its app the same way. YemeniCommunity (2026-12-17): `cd backend/YemeniCommunity.Api && dotnet
        // publish …` and `cd backend/YemeniCommunity.Api/publish && dotnet YemeniCommunity.Api.dll` at the root
        // were asked "which startCommand should the repository root use?" across three folders.
        if (declaration.Source is not (ExplicitSource.Procfile or ExplicitSource.RenderYaml)
            || declaration.StartCommand is not { } command)
            return declaration;

        var directory = RepositoryPath.Normalize(declaration.AppRoot) ?? declaration.AppRoot;
        if (run.Deployables.Any(d => d.AppRoot == directory))
            return declaration;
        var candidates = DeployableRoots(run.Deployables, directory);
        if (candidates.Count < 2)
            return declaration;

        if (NamedApp(run, declaration, command, directory, candidates) is not { } binding)
            return declaration;

        if (binding.Status != DetectionStatus.Detected || !string.Equals(binding.Command, command, StringComparison.Ordinal))
            run.RebasedStarts[(binding.AppRoot, binding.Command)] = (binding.Status, binding.Reason);
        return declaration with
        {
            AppRoot = binding.AppRoot,
            StartCommand = binding.Command,
            BuildCommand = MovedTo(run, declaration, declaration.BuildCommand, directory, binding.AppRoot),
            InstallCommand = MovedTo(run, declaration, declaration.InstallCommand, directory, binding.AppRoot),
            ReleaseCommand = MovedTo(run, declaration, declaration.ReleaseCommand, directory, binding.AppRoot),
            Evidence = [.. declaration.Evidence, .. binding.Evidence],
        };
    }

    /// <summary>
    /// A declaration's other command, rewritten to run from <paramref name="app"/> as its start command was.
    /// Null — leaving the field to detection — when it cannot be rewritten exactly into that app: a command
    /// written for the repository root, run unchanged from the app's folder, would run in the wrong place.
    /// </summary>
    private static string? MovedTo(Run run, ExplicitServiceDeclaration declaration, string? command, string directory, string app)
    {
        if (command is null)
            return null;
        var binding = NamedApp(run, declaration, command, directory, [app]);
        if (binding is { Status: DetectionStatus.Detected } moved && moved.AppRoot == app)
            return moved.Command;
        run.Reasons.Add(
            $"{declaration.SourcePath} runs '{command}' from {Label(directory)}, which DeployAt cannot rewrite to run from {app}'s folder, so it is not applied");
        return null;
    }

    /// <summary>
    /// The one candidate app <paramref name="command"/> names, relative to <paramref name="directory"/>
    /// (a directory it changes into first, else a module path), with the command rewritten to run from
    /// that app. Null when it names none, or several.
    /// </summary>
    private static ProcfileBinding? NamedApp(
        Run run, ExplicitServiceDeclaration declaration, string command, string directory, IReadOnlyList<string> candidates)
    {
        string? AppOf(string? path) => path is null
            ? null
            : candidates.Where(c => RepositoryPath.IsUnder(path, c)).OrderByDescending(c => c.Length).FirstOrDefault();

        var changes = CdInto.Matches(command).Concat(DirectoryFlag.Matches(command))
            .Select(m => (Match: m, Path: RepositoryPath.Combine(directory, m.Groups["dir"].Value.Trim('"', '\''))))
            .Select(x => (x.Match, x.Path, App: AppOf(x.Path)))
            .ToList();
        var changesInto = changes.Where(x => x.App is not null).Select(x => x.App!).Distinct(StringComparer.Ordinal).ToList();
        if (changesInto.Count > 0)
            return changesInto.Count == 1 ? RebaseDirectories(declaration, command, changesInto[0], changes) : null;

        // `uvicorn services.api.main:app`, `celery -A services.worker.tasks`: the longest dotted prefix
        // that is an app's directory. `uvicorn.workers.UvicornWorker` names no directory and is ignored.
        var modules = command.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(token => token.Split(':')[0])
            .Where(token => ModulePath.IsMatch(token))
            .Distinct(StringComparer.Ordinal)
            .Select(module =>
            {
                var segments = module.Split('.');
                for (var length = segments.Length; length >= 1; length--)
                {
                    var path = RepositoryPath.Combine(directory, string.Join('/', segments.Take(length)));
                    if (path is not null && candidates.Contains(path, StringComparer.Ordinal))
                        return (Module: module, App: path, Remainder: segments.Skip(length).ToArray());
                }

                return (Module: module, App: (string?)null, Remainder: Array.Empty<string>());
            })
            .Where(x => x.App is not null)
            .ToList();
        var apps = modules.Select(m => m.App!).Distinct(StringComparer.Ordinal).ToList();
        return apps.Count == 1 ? RebaseModules(run, declaration, command, apps[0], modules.Select(m => (m.Module, m.Remainder)).ToList()) : null;
    }

    /// <summary>
    /// <c>cd services/api &amp;&amp;</c> dropped and <c>--app-dir services/api</c> made <c>.</c> (a deeper
    /// directory keeps the part below the app). Exact: the command does the same thing from the app's folder.
    /// </summary>
    private static ProcfileBinding RebaseDirectories(
        ExplicitServiceDeclaration declaration,
        string command,
        string app,
        IReadOnlyList<(Match Match, string? Path, string? App)> changes)
    {
        var elsewhere = changes.FirstOrDefault(x => x.App != app);
        if (elsewhere.Match is not null)
            return Unrewritable(declaration, command, app,
                $"it also changes into {elsewhere.Match.Groups["dir"].Value}, outside {app}");

        var rewritten = command;
        foreach (var (match, path, _) in changes.OrderByDescending(x => x.Match.Index))
        {
            var relative = RepositoryPath.RelativeTo(path, app)!;
            string replacement;
            if (match.Groups["flag"].Success)
                replacement = $"--{match.Groups["flag"].Value}{match.Groups["sep"].Value}{(relative.Length == 0 ? "." : relative)}";
            else
            {
                var lead = match.Groups["lead"].Value;
                replacement = relative.Length == 0 ? lead : $"{lead}{(lead.Length == 0 ? "" : " ")}cd {relative} &&";
            }

            rewritten = rewritten[..match.Index] + replacement + rewritten[(match.Index + match.Length)..];
        }

        rewritten = rewritten.Trim();
        return new ProcfileBinding(app, rewritten, DetectionStatus.Detected, null,
            rewritten == command ? [] : [RebaseEvidence(declaration, command, app, rewritten)]);
    }

    /// <summary>
    /// <c>services.worker.tasks</c> run from <c>services/worker</c> is <c>tasks</c> — but only when the
    /// app holds that module, and only on the assumption that it imports without the directory prefix as
    /// a package, which is why it is Defaulted. A module the app does not hold, or one that is the app's
    /// own folder, cannot be rewritten: Inconclusive, naming the command.
    /// </summary>
    private static ProcfileBinding RebaseModules(
        Run run,
        ExplicitServiceDeclaration declaration,
        string command,
        string app,
        IReadOnlyList<(string Module, string[] Remainder)> modules)
    {
        var rewritten = command;
        var files = new List<string>();
        foreach (var (module, rest) in modules)
        {
            if (rest.Length == 0)
                return Unrewritable(declaration, command, app, $"{module} is {app}'s own folder, which has no module name from inside it");

            var relative = string.Join('/', rest);
            var file = new[] { $"{relative}.py", $"{relative}/__init__.py" }
                .Select(f => RepositoryPath.Combine(app, f)!)
                .FirstOrDefault(f => SnapshotManifests.FileExists(run.Snapshot, f));
            if (file is null)
                return Unrewritable(declaration, command, app, $"{app} holds no {relative}.py or {relative}/__init__.py for {module}");

            files.Add(file);
            rewritten = Regex.Replace(rewritten, $@"(?<=^|\s){Regex.Escape(module)}(?=:|\s|$)", string.Join('.', rest));
        }

        var named = string.Join(", ", modules.Select(m => m.Module));
        return new ProcfileBinding(app, rewritten, DetectionStatus.Defaulted,
            $"{declaration.SourcePath} names {named} from the repository root; {app} runs from its own folder, so DeployAt starts it as "
            + $"'{rewritten}', which assumes the module imports without the folder above it as a package",
            [
                RebaseEvidence(declaration, command, app, rewritten),
                ExplicitConfig.Evidence(files[0], $"{files[0]} is the module {declaration.SourcePath}'s '{command}' names; from {app} it starts as '{rewritten}'"),
            ]);
    }

    private static ProcfileBinding Unrewritable(ExplicitServiceDeclaration declaration, string command, string app, string why) =>
        new(app, command, DetectionStatus.Inconclusive,
            $"{declaration.SourcePath} runs '{command}' from the repository root, but {app} runs from its own folder and {why}, "
            + "so DeployAt cannot rewrite it to run there; set the start command for this app",
            []);

    private static Evidence RebaseEvidence(ExplicitServiceDeclaration declaration, string command, string app, string rewritten) =>
        ExplicitConfig.Evidence(declaration.SourcePath,
            $"{declaration.SourcePath} runs '{command}' from the repository root; {app} runs from its own folder, so it starts as '{rewritten}'");

    /// <summary>
    /// The deployable a declaration is about: the one at its app root (by role when two share it, D6),
    /// or, when its directory holds none, the only one below it — a root Procfile in a repository whose
    /// one app lives in <c>server/</c>. -1 when there is none or more than one.
    /// </summary>
    private static int DeclarationTarget(List<DeployableUnit> deployables, ExplicitServiceDeclaration declaration, string appRoot)
    {
        var here = deployables.Select((d, i) => (d, i)).Where(x => x.d.AppRoot == appRoot).ToList();
        if (here.Count > 0)
        {
            var byRole = here.FirstOrDefault(x => x.d.Role == declaration.Role);
            return byRole.d is not null ? byRole.i : here[0].i;
        }

        var below = deployables.Select((d, i) => (d, i)).Where(x => RepositoryPath.IsUnder(x.d.AppRoot, appRoot)).ToList();
        if (below.Select(x => x.d.AppRoot).Distinct(StringComparer.Ordinal).Count() == 1)
            return below[0].i;

        // Railway's monorepo layout: one file at the root, building with the Dockerfile of the one app it
        // deploys. A .NET repository with three web projects was asked which of eight folders the root's
        // railway.toml was for, though its dockerfilePath named iDaara.Server/Dockerfile. The deepest app
        // holding that Dockerfile is the answer; a Dockerfile in no app leaves the question open.
        var owner = DockerfileOwner(below, declaration);
        return owner?.i ?? -1;
    }

    /// <summary>
    /// The one app detection already builds with <paramref name="dockerfile"/>, for a Dockerfile in no app's
    /// folder. DeployAt's own repository (2026-12-17): a root railway.toml naming <c>src/Dockerfile</c>, which
    /// builds <c>src/DeployAI.Api</c> from <c>src</c>, was asked which of three apps it was for.
    /// </summary>
    private static (DeployableUnit d, int i)? BuiltFrom(IEnumerable<(DeployableUnit d, int i)> candidates, string dockerfile)
    {
        var building = candidates
            .Where(x => x.d.Build.DockerfilePath.Value is { } path && RepositoryPath.Normalize(path) == dockerfile)
            .ToList();
        return building.Select(x => x.d.AppRoot).Distinct(StringComparer.Ordinal).Count() == 1 ? building[0] : null;
    }

    private static (DeployableUnit d, int i)? DockerfileOwner(
        IEnumerable<(DeployableUnit d, int i)> candidates, ExplicitServiceDeclaration declaration)
    {
        if (RepositoryPath.Normalize(declaration.DockerfilePath) is not { } dockerfile)
            return null;
        var holding = candidates
            .Where(x => x.d.AppRoot.Length > 0 && RepositoryPath.IsUnder(dockerfile, x.d.AppRoot))
            .OrderByDescending(x => x.d.AppRoot.Length)
            .ToList();
        if (holding.Count == 0)
            return BuiltFrom(candidates, dockerfile);
        var deepest = holding[0].d.AppRoot;
        return holding.TakeWhile(x => x.d.AppRoot == deepest).Select(x => x.d.AppRoot).Distinct(StringComparer.Ordinal).Count() == 1
            ? holding[0]
            : null;
    }

    /// <summary>
    /// Whether <paramref name="declaration"/> picked <paramref name="deployable"/> out by its Dockerfile
    /// from a directory that holds more than it: the file naming which app the repository deploys.
    /// </summary>
    private static bool NamesByDockerfile(ExplicitServiceDeclaration declaration, DeployableUnit deployable)
    {
        var declaredRoot = RepositoryPath.Normalize(declaration.AppRoot) ?? declaration.AppRoot;
        return declaredRoot != deployable.AppRoot
               && deployable.AppRoot.Length > 0
               && RepositoryPath.Normalize(declaration.DockerfilePath) is { } dockerfile
               && (RepositoryPath.IsUnder(dockerfile, deployable.AppRoot)
                   // A Dockerfile above the app that builds it (BuiltFrom) names it as surely.
                   || RepositoryPath.Normalize(deployable.Build.DockerfilePath.Value) == dockerfile);
    }

    /// <summary>
    /// When a declared process runs (plan item 3.3): the schedule its file gives a job, read once here so
    /// the cron service a later plan creates never re-reads the repository for it (DD-2). A job its file
    /// gives no schedule is Inconclusive, not NotApplicable: a cron job with no schedule is a question,
    /// never "runs at no time".
    /// </summary>
    internal static DetectedValue<string> DeclaredSchedule(ExplicitServiceDeclaration declaration, string name)
    {
        if (declaration.Role != UnitRole.Job)
            return DetectedValue<string>.NotApplicable($"{name} is a worker, which runs continuously rather than on a schedule");
        if (declaration.CronSchedule is not { } schedule)
            return DetectedValue<string>.Inconclusive($"{declaration.SourcePath} declares job {name} with no schedule");
        return DetectedValue<string>.Detected(schedule, 1.0,
            ExplicitConfig.Evidence(declaration.SourcePath, $"{declaration.SourcePath} schedules job {name} at '{schedule}'"));
    }

    private static bool IsBackgroundProcess(ExplicitServiceDeclaration declaration) =>
        declaration.Role is UnitRole.Worker or UnitRole.Job;

    private static bool DeclaresHttpProcess(ExplicitServiceDeclaration declaration) =>
        declaration.Role is UnitRole.Website or UnitRole.Server;

    /// <summary>
    /// A declaration that could not be placed: a question offering <paramref name="candidates"/>, or,
    /// when the repository has no deployable to offer, a reason — a question nobody can answer is noise.
    /// </summary>
    private static void AskWhereItIsFor(Run run, string appRoot, IReadOnlyList<string> candidates, string reason)
    {
        if (candidates.Count == 0)
            run.Reasons.Add(reason);
        else
            Ask(run, SpecOverrideFields.StartCommand, appRoot, candidates, reason);
    }

    private static IReadOnlyList<string> DeployableRoots(IEnumerable<DeployableUnit> deployables, string under) =>
        deployables
            .Select(d => d.AppRoot)
            .Where(root => RepositoryPath.IsUnder(root, under))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(root => root, StringComparer.Ordinal)
            .ToList();

    /// <summary>Most specific first: DeployAt's own file, then Railway's, then Render's, then a Procfile.</summary>
    private static int Precedence(ExplicitSource source) => source switch
    {
        ExplicitSource.DeployAtJson => 0,
        ExplicitSource.RailwayConfig => 1,
        ExplicitSource.RenderYaml => 2,
        _ => 3,
    };

    /// <summary><paramref name="deployable"/> with what <paramref name="declarations"/> (in precedence order) say applied.</summary>
    private static DeployableUnit ApplyDeclared(
        Run run,
        DeployableUnit deployable,
        IReadOnlyList<ExplicitServiceDeclaration> declarations,
        IReadOnlyList<ExplicitDockerfile> dockerfiles)
    {
        var unit = deployable.AppRoot;

        if (Declared(run, unit, SpecOverrideFields.DockerfilePath, declarations, d => d.DockerfilePath) is { } dockerfile)
            deployable = BuiltByDeclaredDockerfile(run, deployable, dockerfile, dockerfiles);

        deployable = ApplyDeclaredRole(run, deployable, declarations);

        var builtByUser = deployable.Build.Builder.Value == Builder.UserDockerfile;
        // Two files disagreeing on a start command the image's CMD overrules is no question: no answer
        // to it could change how the container starts.
        if (Declared(run, unit, SpecOverrideFields.StartCommand, declarations, d => d.StartCommand, ask: !builtByUser) is { } start)
        {
            var previous = deployable.Run.StartCommand;
            var startCommand = builtByUser
                // The image's own CMD is how the container starts; the declaration is kept as evidence.
                ? new DetectedValue<string>(default, DetectionStatus.NotApplicable, 0,
                    start.Evidence.Concat(previous.Evidence ?? []).ToArray(),
                    $"{previous.Reason ?? "the Dockerfile says how the container starts"}; {start.Source.SourcePath} also declares '{start.Value}'",
                    false)
                : DeclaredStart(run, unit, start, start.Evidence.Concat(previous.Evidence ?? []).ToArray());
            deployable = deployable with { Run = deployable.Run with { StartCommand = startCommand } };
        }

        // Only a Nixpacks build runs the commands; a Dockerfile, DeployAt's own or the user's, decides its own.
        if (deployable.Build.Builder.Value == Builder.Nixpacks)
        {
            if (Declared(run, unit, SpecOverrideFields.BuildCommand, declarations, d => d.BuildCommand) is { } build)
                deployable = deployable with { Build = deployable.Build with { BuildCommand = Detected(build, deployable.Build.BuildCommand) } };
            if (Declared(run, unit, SpecOverrideFields.InstallCommand, declarations, d => d.InstallCommand) is { } install)
                deployable = deployable with { Build = deployable.Build with { InstallCommand = Detected(install, deployable.Build.InstallCommand) } };
        }

        if (Declared(run, unit, SpecOverrideFields.HealthPath, declarations, d => d.HealthPath) is { } health)
            deployable = deployable with { Run = deployable.Run with { HealthPath = DetectedValue<string>.Detected(health.Value, 1, health.Evidence) } };

        if (Declared(run, unit, SpecOverrideFields.Port, declarations,
                d => d.Port?.ToString(CultureInfo.InvariantCulture)) is { } port)
            deployable = deployable with
            {
                Run = deployable.Run with
                {
                    Port = DetectedValue<int>.Detected(int.Parse(port.Value, CultureInfo.InvariantCulture), 1, port.Evidence),
                },
            };

        if (Declared(run, unit, SpecOverrideFields.ReleaseCommand, declarations, d => d.ReleaseCommand) is { } release)
            deployable = deployable with { Run = deployable.Run with { ReleaseCommand = DetectedValue<string>.Detected(release.Value, 1, release.Evidence) } };

        return deployable;
    }

    /// <summary>
    /// A declared start command, as sure as the rewrite that moved it to <paramref name="unit"/> was
    /// (<see cref="BindProcfileProcess"/>); Detected when it was not moved, or moved exactly.
    /// </summary>
    private static DetectedValue<string> DeclaredStart(Run run, string unit, DeclaredValue start, Evidence[] evidence)
    {
        if (!run.RebasedStarts.TryGetValue((unit, start.Value), out var rebased))
            return DetectedValue<string>.Detected(start.Value, 1, evidence);
        return rebased.Status switch
        {
            DetectionStatus.Defaulted => DetectedValue<string>.Defaulted(start.Value, rebased.Reason!, evidence),
            DetectionStatus.Inconclusive => DetectedValue<string>.Inconclusive(rebased.Reason!, evidence),
            _ => DetectedValue<string>.Detected(start.Value, 1, evidence),
        };
    }

    private static DetectedValue<string> Detected(DeclaredValue declared, DetectedValue<string> previous) =>
        DetectedValue<string>.Detected(declared.Value, 1, declared.Evidence.Concat(previous.Evidence ?? []).ToArray());

    /// <summary>A value a declaration sets, the declaration that won, and the evidence of every one that set it.</summary>
    private sealed record DeclaredValue(string Value, ExplicitServiceDeclaration Source, Evidence[] Evidence);

    /// <summary>
    /// The value the highest-precedence declaration gives <paramref name="field"/>, or null when none
    /// does. Any other declaration giving a different value is a question naming both files (step 11(c)).
    /// </summary>
    private static DeclaredValue? Declared(
        Run run,
        string unit,
        string field,
        IReadOnlyList<ExplicitServiceDeclaration> declarations,
        Func<ExplicitServiceDeclaration, string?> read,
        bool ask = true)
    {
        var setting = declarations
            .Select(d => (Declaration: d, Value: read(d)))
            .Where(x => x.Value is not null)
            .ToList();
        if (setting.Count == 0)
            return null;

        var (winner, value) = setting[0];
        var other = setting.FirstOrDefault(x => !string.Equals(x.Value, value, StringComparison.Ordinal));
        if (ask && other.Declaration is not null)
        {
            var candidates = setting.Select(x => x.Value!).Distinct(StringComparer.Ordinal).ToArray();
            Ask(run, field, unit, candidates,
                $"{winner.SourcePath} sets {field} to '{value}' but {other.Declaration.SourcePath} sets it to '{other.Value}'; "
                + $"DeployAt uses {winner.SourcePath}'s until you choose");
        }

        var evidence = setting.SelectMany(x => EvidenceFor(x.Declaration, x.Value!)).Distinct().ToArray();
        return new DeclaredValue(value!, winner, evidence);
    }

    /// <summary>The facts in <paramref name="declaration"/> that name <paramref name="value"/>; all of them when none does.</summary>
    private static IEnumerable<Evidence> EvidenceFor(ExplicitServiceDeclaration declaration, string value)
    {
        var naming = declaration.Evidence.Where(e => e.Fact.Contains(value, StringComparison.Ordinal)).ToList();
        return naming.Count > 0 ? naming : declaration.Evidence;
    }

    /// <summary>
    /// A Dockerfile a declaration names builds the unit, as one found by name does (ApplyDockerfiles), but
    /// only when it is in the repository: a missing one is a question, an unseen one a reason.
    /// </summary>
    private static DeployableUnit BuiltByDeclaredDockerfile(
        Run run, DeployableUnit deployable, DeclaredValue declared, IReadOnlyList<ExplicitDockerfile> dockerfiles)
    {
        var path = declared.Value;
        var source = declared.Source;
        switch (ExplicitConfig.Presence(run.Snapshot, path))
        {
            case PathPresence.Missing:
                Ask(run, SpecOverrideFields.DockerfilePath, deployable.AppRoot, [path],
                    $"{source.SourcePath} builds {Label(deployable.AppRoot)} with {path}, which is not in the repository at this commit, so it is not applied");
                return deployable;
            case PathPresence.CouldNotLook:
                run.Reasons.Add(
                    $"{source.SourcePath} builds {Label(deployable.AppRoot)} with {path}, inside {ExplicitConfig.UnseenRegion(run.Snapshot, path)}, which the repository listing could not see, so it is not applied");
                return deployable;
        }

        // Already built from it: ApplyDockerfiles read the file itself, which knows more than the declaration.
        if (deployable.Build.DockerfilePath is { Status: DetectionStatus.Detected } current && current.Value == path)
            return deployable;

        var context = source.DockerContext ?? source.AppRoot;
        var contextValue = DetectedValue<string>.Detected(context, 1, EvidenceFor(source, Label(context)).ToArray());
        if (dockerfiles.FirstOrDefault(d => d.Path == path) is { } read)
        {
            var built = read.Owner == DockerfileOwnership.User
                ? BuiltByUserDockerfile(run, deployable, read)
                : BuiltByOwnedDockerfile(deployable, read);
            return source.DockerContext is null
                ? built
                : built with { Build = built.Build with { BuildContext = contextValue, WorkingDirectory = contextValue } };
        }

        var evidence = declared.Evidence;
        var notApplicable = $"{path} builds the image, so DeployAt runs no command of its own";
        return deployable with
        {
            Build = deployable.Build with
            {
                Builder = DetectedValue<Builder>.Detected(Builder.UserDockerfile, 1, evidence),
                BuildContext = contextValue,
                WorkingDirectory = contextValue,
                InstallCommand = DetectedValue<string>.NotApplicable(notApplicable),
                BuildCommand = DetectedValue<string>.NotApplicable(notApplicable),
                OutputDirectory = DetectedValue<string>.NotApplicable($"{path} decides what the image holds"),
                DockerfilePath = DetectedValue<string>.Detected(path, 1, evidence),
            },
            Run = deployable.Run with
            {
                StartCommand = DetectedValue<string>.NotApplicable($"{path} says how the container starts"),
            },
        };
    }

    /// <summary>
    /// A declared role that agrees with detection raises its confidence to 1. One that says what the
    /// unit is (<see cref="DistinguishesRole"/>) and disagrees is a question, with the declared role applied at confidence 0
    /// (FirstCandidateRole's pattern): the user's file is the likelier answer, but not a certain one.
    /// </summary>
    private static DeployableUnit ApplyDeclaredRole(Run run, DeployableUnit deployable, IReadOnlyList<ExplicitServiceDeclaration> declarations)
    {
        var unit = deployable.AppRoot;
        var distinguishing = Declared(run, unit, SpecOverrideFields.Role,
            declarations.Where(DistinguishesRole).ToList(),
            d => d.Role is { } r ? RoleText(r) : null);
        var openQuestion = run.Ambiguities.FirstOrDefault(a => a.Field == SpecOverrideFields.Role && a.UnitPath == unit);

        if (distinguishing is not null)
        {
            var declared = distinguishing.Source.Role!.Value;
            if (openQuestion is not null && openQuestion.Candidates.Contains(RoleText(declared), StringComparer.OrdinalIgnoreCase))
            {
                // Detection could not choose, and the repository says which: that is the answer.
                run.Ambiguities.Remove(openQuestion);
                return deployable with { Role = declared, Confidence = 1 };
            }

            if (declared == deployable.Role)
                return deployable with { Confidence = 1 };

            Ask(run, SpecOverrideFields.Role, unit, [RoleText(declared), RoleText(deployable.Role)],
                $"{distinguishing.Source.SourcePath} says {Label(unit)} is a {RoleText(declared)}, but DeployAt detected a {RoleText(deployable.Role)}");
            return deployable with { Role = declared, Confidence = 0 };
        }

        // An "HTTP process" declaration agreeing with what was detected; it settles no open question.
        var agrees = declarations.Any(d => d.Role == deployable.Role
                                           || (d.Role == UnitRole.Server && deployable.Role == UnitRole.Website));
        return agrees && openQuestion is null && deployable.Confidence > 0 ? deployable with { Confidence = 1 } : deployable;
    }

    /// <summary>
    /// Whether the declaration's role says what the unit is, as opposed to "something serving HTTP":
    /// any role in <c>deployat.json</c>, Render's static site, and a worker or cron job from any file
    /// (one reaches here only when no HTTP process is declared beside it, so it describes the unit itself).
    /// </summary>
    private static bool DistinguishesRole(ExplicitServiceDeclaration declaration) =>
        declaration.Role is { } role
        && (declaration.Source == ExplicitSource.DeployAtJson
            || role is UnitRole.Worker or UnitRole.Job
            || (declaration.Source == ExplicitSource.RenderYaml && role == UnitRole.Website));

    private static string RoleText(UnitRole role) =>
        UnitRoles.ToDeploymentPartRole(role) ?? role.ToString().ToLowerInvariant();

    private static string ServiceLabel(ExplicitServiceDeclaration declaration) =>
        declaration.Name is null ? "a service" : $"'{declaration.Name}'";
}
