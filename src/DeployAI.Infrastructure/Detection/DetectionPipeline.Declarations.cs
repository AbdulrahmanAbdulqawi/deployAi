using System.Globalization;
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
        foreach (var declaration in declarations)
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
                    run.Processes.Add(new DeclaredProcess(
                        deployable.AppRoot,
                        declaration.Name ?? RoleText(declaration.Role!.Value),
                        declaration.Role!.Value,
                        command,
                        declaration.Evidence.ToArray()));
            }

            applying[index] = list.Where(d => !IsBackgroundProcess(d)).ToList();
        }

        foreach (var (index, list) in applying)
        {
            var ordered = list
                .OrderBy(d => Precedence(d.Source))
                .ThenBy(d => d.SourcePath, StringComparer.Ordinal)
                .ToList();
            run.Deployables[index] = ApplyDeclared(run, run.Deployables[index], ordered, dockerfiles);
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
        return below.Select(x => x.d.AppRoot).Distinct(StringComparer.Ordinal).Count() == 1 ? below[0].i : -1;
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
                : DetectedValue<string>.Detected(start.Value, 1, start.Evidence.Concat(previous.Evidence ?? []).ToArray());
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
