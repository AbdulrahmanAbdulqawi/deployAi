using DeployAI.Core.Deployments;
using DeployAI.Core.Detection;

namespace DeployAI.Tests.Detection;

/// <summary>
/// Applying a project's stored choices to the override-free detection result (DD-5, research §6.1
/// step 12).
/// </summary>
/// <remarks>
/// "Change how this deploys" used to replace a target's stored config wholesale, dropping compose,
/// domain and port fields with one edit. An override is therefore one field of one unit, and applying
/// it touches that field and nothing else. A choice that no longer fits the repository is never
/// dropped silently and never applied silently: it becomes a question the user is asked again.
/// </remarks>
public class DetectionOverridesTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

    private static Evidence Ev(string path, string fact) => new(path, fact, "test", EvidenceTiers.OwnManifest);

    private static DetectedValue<string> Str(string value, string path) =>
        DetectedValue<string>.Detected(value, 0.8, Ev(path, $"says {value}"));

    private static DeployableUnit Deployable(string appRoot, UnitRole role = UnitRole.Website, double confidence = 0.6)
    {
        var manifest = RepositoryPath.Combine(appRoot, "package.json")!;
        return new DeployableUnit(
            appRoot,
            role,
            Str("vite", manifest),
            DetectedValue<string>.Defaulted("20", "no engines field; current LTS"),
            new DetectedBuild(
                DetectedValue<Builder>.Detected(Builder.Static, 0.9, Ev(manifest, "static output")),
                Str(appRoot, manifest),
                Str(appRoot, manifest),
                Str("npm ci", manifest),
                Str("npm run build", manifest),
                Str(RepositoryPath.Combine(appRoot, "dist")!, manifest),
                DetectedValue<string>.NotApplicable("static build")),
            new DetectedRun(
                Str("npm start", manifest),
                DetectedValue<int>.Detected(3000, 0.8, Ev(RepositoryPath.Combine(appRoot, "server.js")!, "listen(3000)")),
                DetectedValue<string>.Defaulted("/", "site root")),
            confidence);
    }

    private static Unit UnitAt(string appRoot) =>
        new(appRoot, appRoot, Ecosystem.Node, RepositoryPath.Combine(appRoot, "package.json")!, null,
            UnitKind.Application, [], InExampleDirectory: false, ManifestReadable: true);

    /// <summary>
    /// Three units: <c>web</c> and <c>api</c> deploy, <c>tools</c> is a unit that does not. Two
    /// questions are open: what <c>web</c> is, and whether <c>api</c> deploys.
    /// </summary>
    private static DetectionResult Raw(params Ambiguity[] extra) => new(
        SnapshotFixture.DefaultSha,
        PipelineVersion: 1,
        Workspaces: [],
        Units: [UnitAt("api"), UnitAt("tools"), UnitAt("web")],
        Deployables: [Deployable("web"), Deployable("api", UnitRole.Server)],
        Ambiguities:
        [
            new Ambiguity(SpecOverrideFields.Role, "web", ["website", "server"], "vite and express both match"),
            new Ambiguity(SpecOverrideFields.Deploy, "api", ["true", "false"], "api looks like a dev server"),
            .. extra,
        ],
        OverridesApplied: [],
        IsInconclusive: false,
        InconclusiveReasons: []);

    private static SpecOverride Ov(string unit, string field, string value, string fingerprint = "") =>
        new(unit, field, value, fingerprint, "user-1", At);

    private static DeployableUnit Unit(DetectionResult result, string appRoot) =>
        result.Deployables.Single(d => d.AppRoot == appRoot);

    // ---- fields -----------------------------------------------------------------------------

    [Fact]
    public void NoOverrides_GiveTheRawResultBack()
    {
        var raw = Raw();

        var applied = DetectionOverrides.Apply(raw, []);

        Assert.Equal(DetectionJson.SerializeResult(raw), DetectionJson.SerializeResult(applied));
        Assert.Empty(applied.OverridesApplied);
    }

    [Fact]
    public void ReleaseCommandsAndDeclaredProcesses_PassThroughEveryOverride_Unchanged()
    {
        // Plan item 1.23 added both to the result; Apply rebuilds the result with `raw with {...}`, so
        // they must survive an applied override, a refused one and a deploy=false alike.
        var release = DetectedValue<string>.Detected("npm run migrate", 1, Ev("web/Procfile", "release: npm run migrate"));
        var process = new DeclaredProcess("web", "worker", UnitRole.Worker, "node worker.js", [Ev("web/Procfile", "worker: node worker.js")]);
        var baseline = Raw();
        var raw = baseline with
        {
            Deployables = baseline.Deployables
                .Select(d => d.AppRoot == "web" ? d with { Run = d.Run with { ReleaseCommand = release } } : d)
                .ToArray(),
            Processes = [process],
        };

        var applied = DetectionOverrides.Apply(raw,
        [
            Ov("web", SpecOverrideFields.Port, "8080"),
            Ov("web", SpecOverrideFields.StartCommand, "node other.js"),
            Ov("gone", SpecOverrideFields.Port, "1"),
            Ov("api", SpecOverrideFields.Deploy, "false"),
        ]);

        Assert.Same(release, Unit(applied, "web").Run.ReleaseCommand);
        Assert.Equal(8080, Unit(applied, "web").Run.Port.Value);
        Assert.Equal([process], applied.Processes);
    }

    [Fact]
    public void AReleaseCommandOverride_AnswersTheQuestionTwoFilesRaised_EvenOnAResultThatNeverLooked()
    {
        // Pipeline version 1 results carry no release command at all; the answer still applies.
        var raw = Raw(new Ambiguity(SpecOverrideFields.ReleaseCommand, "web", ["npm run migrate", "npx prisma migrate deploy"],
            "railway.json and Procfile disagree"));

        var applied = DetectionOverrides.Apply(raw, [Ov("web", SpecOverrideFields.ReleaseCommand, "npx prisma migrate deploy")]);

        var release = Unit(applied, "web").Run.ReleaseCommand;
        Assert.NotNull(release);
        Assert.Equal(DetectionStatus.UserSet, release!.Status);
        Assert.Equal("npx prisma migrate deploy", release.Value);
        Assert.DoesNotContain(applied.Ambiguities, a => a.Field == SpecOverrideFields.ReleaseCommand);
        Assert.Single(applied.OverridesApplied);
    }

    [Fact]
    public void PortOverride_SetsThePort_AndTouchesNothingElse()
    {
        var raw = Raw();
        var port = Unit(raw, "web").Run.Port;
        var ov = Ov("web", SpecOverrideFields.Port, "8080", port.Fingerprint());

        var applied = DetectionOverrides.Apply(raw, [ov]);

        var web = Unit(applied, "web");
        Assert.Equal(8080, web.Run.Port.Value);
        Assert.Equal(DetectionStatus.UserSet, web.Run.Port.Status);
        Assert.False(web.Run.Port.RepositoryChangedSinceChosen);
        Assert.Equal(port.Evidence, web.Run.Port.Evidence);
        Assert.Equal([ov], applied.OverridesApplied);

        // Field by field: the rest of this unit, and the other unit, are as detected.
        Assert.Equal(Unit(raw, "web") with { Run = Unit(raw, "web").Run with { Port = web.Run.Port } }, web);
        Assert.Same(Unit(raw, "api"), Unit(applied, "api"));
        Assert.Equal(3000, Unit(applied, "api").Run.Port.Value);
    }

    [Fact]
    public void EvidenceThatChangedSinceTheChoice_KeepsTheChoice_AndSaysSo()
    {
        var chosenAgainst = DetectedValue<int>.Detected(3000, 0.8, Ev("web/server.js", "listen(4000)"));
        var ov = Ov("web", SpecOverrideFields.Port, "8080", chosenAgainst.Fingerprint());

        var applied = DetectionOverrides.Apply(Raw(), [ov]);

        var port = Unit(applied, "web").Run.Port;
        Assert.Equal(8080, port.Value);
        Assert.Equal(DetectionStatus.UserSet, port.Status);
        Assert.True(port.RepositoryChangedSinceChosen);
        Assert.Equal([ov], applied.OverridesApplied);
    }

    [Theory]
    [InlineData(SpecOverrideFields.Framework, "next")]
    [InlineData(SpecOverrideFields.BuildContext, "")]
    [InlineData(SpecOverrideFields.WorkingDirectory, "web/app")]
    [InlineData(SpecOverrideFields.InstallCommand, "pnpm install")]
    [InlineData(SpecOverrideFields.BuildCommand, "pnpm build")]
    [InlineData(SpecOverrideFields.OutputDirectory, "web/build")]
    [InlineData(SpecOverrideFields.DockerfilePath, "web/Dockerfile")]
    [InlineData(SpecOverrideFields.StartCommand, "node server.js")]
    [InlineData(SpecOverrideFields.HealthPath, "/healthz")]
    public void StringOverride_SetsItsOwnField(string field, string value)
    {
        var applied = DetectionOverrides.Apply(Raw(), [Ov("web", field, value)]);

        var web = Unit(applied, "web");
        var target = field switch
        {
            SpecOverrideFields.Framework => web.Framework,
            SpecOverrideFields.BuildContext => web.Build.BuildContext,
            SpecOverrideFields.WorkingDirectory => web.Build.WorkingDirectory,
            SpecOverrideFields.InstallCommand => web.Build.InstallCommand,
            SpecOverrideFields.BuildCommand => web.Build.BuildCommand,
            SpecOverrideFields.OutputDirectory => web.Build.OutputDirectory,
            SpecOverrideFields.DockerfilePath => web.Build.DockerfilePath,
            SpecOverrideFields.StartCommand => web.Run.StartCommand,
            SpecOverrideFields.HealthPath => web.Run.HealthPath,
            _ => throw new ArgumentOutOfRangeException(nameof(field)),
        };
        Assert.Equal(DetectionStatus.UserSet, target.Status);
        Assert.Equal(value, target.Value);
        Assert.Single(applied.OverridesApplied);
    }

    [Theory]
    [InlineData("/web/")]
    [InlineData("./web")]
    [InlineData("web\\")]
    public void UnitPath_IsMatchedInTheRepositoryPathForm(string unitPath)
    {
        var applied = DetectionOverrides.Apply(Raw(), [Ov(unitPath, SpecOverrideFields.Port, "8080")]);

        Assert.Equal(8080, Unit(applied, "web").Run.Port.Value);
        Assert.Single(applied.OverridesApplied);
    }

    [Fact]
    public void AStoredValueThatNoLongerParses_IsAQuestion_NotAnExceptionOrTheDetectedValue()
    {
        var ov = Ov("web", SpecOverrideFields.Port, "abc");

        var applied = DetectionOverrides.Apply(Raw(), [ov]);

        var port = Unit(applied, "web").Run.Port;
        Assert.Equal(DetectionStatus.Inconclusive, port.Status);
        Assert.Contains("'abc'", port.Reason);
        var question = Assert.Single(applied.Ambiguities, a => a.Field == SpecOverrideFields.Port);
        Assert.Equal("web", question.UnitPath);
        Assert.Contains("'abc'", question.Reason);
        Assert.Empty(applied.OverridesApplied);
    }

    // ---- role -------------------------------------------------------------------------------

    [Theory]
    [InlineData("server", UnitRole.Server)]
    [InlineData("Server", UnitRole.Server)]
    [InlineData("WEBSITE", UnitRole.Website)]
    [InlineData("worker", UnitRole.Worker)]
    [InlineData("job", UnitRole.Job)]
    public void RoleOverride_SetsTheRole_IsCertain_AndAnswersTheRoleQuestion(string value, UnitRole expected)
    {
        var ov = Ov("web", SpecOverrideFields.Role, value);

        var applied = DetectionOverrides.Apply(Raw(), [ov]);

        var web = Unit(applied, "web");
        Assert.Equal(expected, web.Role);
        Assert.Equal(1, web.Confidence);
        Assert.DoesNotContain(applied.Ambiguities, a => a.Field == SpecOverrideFields.Role && a.UnitPath == "web");
        // The other unit's open question is still open.
        Assert.Contains(applied.Ambiguities, a => a.Field == SpecOverrideFields.Deploy && a.UnitPath == "api");
        Assert.Equal([ov], applied.OverridesApplied);
    }

    [Fact]
    public void RoleOverride_AcceptsTheDeploymentPartRoleStrings()
    {
        var applied = DetectionOverrides.Apply(Raw(),
        [
            Ov("web", SpecOverrideFields.Role, DeploymentPartRoles.Server),
            Ov("api", SpecOverrideFields.Role, DeploymentPartRoles.Website),
        ]);

        Assert.Equal(UnitRole.Server, Unit(applied, "web").Role);
        Assert.Equal(UnitRole.Website, Unit(applied, "api").Role);
    }

    [Theory]
    [InlineData("banana")]
    [InlineData("1")]
    [InlineData("database")]
    [InlineData("")]
    public void RoleOverride_ThatIsNotARole_IsAQuestion_AndLeavesTheDetectedRole(string value)
    {
        var applied = DetectionOverrides.Apply(Raw(), [Ov("web", SpecOverrideFields.Role, value)]);

        Assert.Equal(UnitRole.Website, Unit(applied, "web").Role);
        Assert.Equal(0.6, Unit(applied, "web").Confidence);
        Assert.Contains(applied.Ambiguities, a =>
            a.Field == SpecOverrideFields.Role && a.UnitPath == "web" && a.Reason.Contains($"'{value}'"));
        Assert.Empty(applied.OverridesApplied);
    }

    // ---- deploy -----------------------------------------------------------------------------

    [Fact]
    public void DeployFalse_RemovesTheDeployable_ButKeepsTheUnit()
    {
        var ov = Ov("api", SpecOverrideFields.Deploy, "false");

        var applied = DetectionOverrides.Apply(Raw(), [ov]);

        Assert.Equal(["web"], applied.Deployables.Select(d => d.AppRoot));
        Assert.Contains(applied.Units, u => u.AppRoot == "api");
        Assert.Equal(3, applied.Units.Count);
        Assert.DoesNotContain(applied.Ambiguities, a => a.Field == SpecOverrideFields.Deploy && a.UnitPath == "api");
        Assert.Equal([ov], applied.OverridesApplied);
    }

    [Fact]
    public void DeployTrue_IsCertain_AndAnswersTheDeployQuestionsThatNameTheUnit()
    {
        var raw = Raw(
            new Ambiguity(SpecOverrideFields.Deploy, "", ["api", "web"], "both look like the server"),
            new Ambiguity(SpecOverrideFields.Deploy, "tools", ["true", "false"], "tools has a start script"));
        var ov = Ov("api", SpecOverrideFields.Deploy, "true");

        var applied = DetectionOverrides.Apply(raw, [ov]);

        Assert.Equal(1, Unit(applied, "api").Confidence);
        Assert.Equal(["web", "api"], applied.Deployables.Select(d => d.AppRoot));
        var deployQuestions = applied.Ambiguities.Where(a => a.Field == SpecOverrideFields.Deploy).ToList();
        Assert.Equal(["tools"], deployQuestions.Select(a => a.UnitPath));
        Assert.Equal([ov], applied.OverridesApplied);
    }

    [Theory]
    [InlineData("maybe")]
    [InlineData("yes")]
    [InlineData("")]
    public void DeployOverride_ThatIsNotTrueOrFalse_IsAQuestion(string value)
    {
        var applied = DetectionOverrides.Apply(Raw(), [Ov("api", SpecOverrideFields.Deploy, value)]);

        Assert.Equal(["web", "api"], applied.Deployables.Select(d => d.AppRoot));
        Assert.Contains(applied.Ambiguities, a =>
            a.Field == SpecOverrideFields.Deploy && a.UnitPath == "api" && a.Reason.Contains($"'{value}'"));
        Assert.Empty(applied.OverridesApplied);
    }

    // ---- choices that no longer fit ---------------------------------------------------------

    [Fact]
    public void OverrideForAUnitNoLongerInTheRepository_IsAQuestion_NotApplied()
    {
        var ov = Ov("old/api", SpecOverrideFields.Port, "8080");

        var applied = DetectionOverrides.Apply(Raw(), [ov]);

        var question = Assert.Single(applied.Ambiguities, a => a.UnitPath == "old/api");
        Assert.Equal(SpecOverrideFields.Port, question.Field);
        Assert.Equal(["8080"], question.Candidates);
        Assert.Equal("You chose '8080' for 'old/api', which is no longer in the repository at this commit.", question.Reason);
        Assert.Empty(applied.OverridesApplied);
        Assert.Equal(3000, Unit(applied, "web").Run.Port.Value);
    }

    [Fact]
    public void OverrideForAUnitThatNoLongerDeploys_IsAQuestion_NotApplied()
    {
        // tools is still a unit, but detection no longer makes it a deployable: there is no port to set.
        var applied = DetectionOverrides.Apply(Raw(), [Ov("tools", SpecOverrideFields.Port, "8080")]);

        var question = Assert.Single(applied.Ambiguities, a => a.UnitPath == "tools");
        Assert.Equal(SpecOverrideFields.Port, question.Field);
        Assert.Equal(["8080"], question.Candidates);
        Assert.Contains("'8080'", question.Reason);
        Assert.Empty(applied.OverridesApplied);
    }

    [Fact]
    public void DeployTrue_ForAUnitThatIsNoLongerDeployable_IsAQuestion()
    {
        var applied = DetectionOverrides.Apply(Raw(), [Ov("tools", SpecOverrideFields.Deploy, "true")]);

        Assert.DoesNotContain(applied.Deployables, d => d.AppRoot == "tools");
        Assert.Contains(applied.Ambiguities, a => a.Field == SpecOverrideFields.Deploy && a.UnitPath == "tools" && a.Reason.Contains("'true'"));
        Assert.Empty(applied.OverridesApplied);
    }

    [Fact]
    public void SolutionOverride_IsNotAppliedYet_AndSaysSo()
    {
        var ov = Ov("", SpecOverrideFields.Solution, "src/App.sln");

        var applied = DetectionOverrides.Apply(Raw(), [ov]);

        var question = Assert.Single(applied.Ambiguities, a => a.Field == SpecOverrideFields.Solution);
        Assert.Equal(["src/App.sln"], question.Candidates);
        Assert.Contains("not supported yet", question.Reason);
        Assert.Empty(applied.OverridesApplied);
    }

    [Fact]
    public void OverrideOfAnUnknownField_IsAQuestion_NotApplied()
    {
        var applied = DetectionOverrides.Apply(Raw(), [Ov("web", "colour", "blue")]);

        Assert.Contains(applied.Ambiguities, a => a.Field == "colour" && a.UnitPath == "web");
        Assert.Empty(applied.OverridesApplied);
    }

    // ---- the result as a whole --------------------------------------------------------------

    [Fact]
    public void OverridesApplied_IsExactlyTheOnesThatTookEffect()
    {
        var port = Ov("web", SpecOverrideFields.Port, "8080");
        var role = Ov("api", SpecOverrideFields.Role, "worker");
        var stalePort = Ov("api", SpecOverrideFields.Port, "eighty");
        var gone = Ov("old", SpecOverrideFields.BuildCommand, "make");
        var solution = Ov("", SpecOverrideFields.Solution, "App.sln");

        var applied = DetectionOverrides.Apply(Raw(), [gone, stalePort, port, solution, role]);

        Assert.Equal(2, applied.OverridesApplied.Count);
        Assert.Contains(port, applied.OverridesApplied);
        Assert.Contains(role, applied.OverridesApplied);
    }

    [Fact]
    public void ThePlanShape_IsChosenAgain_OverTheDeployablesTheAnswersLeave()
    {
        // A cached raw result with the user's answers applied must plan like a fresh detection with them:
        // turning off the server of a full-stack plan leaves one app, not a full-stack plan with no server.
        var raw = Raw() with { Ambiguities = [], PlanShape = DeploymentPlanKind.CoolifyFullStack };

        var applied = DetectionOverrides.Apply(raw, [Ov("api", SpecOverrideFields.Deploy, "false")]);

        Assert.Equal(DeploymentPlanKind.CoolifySingle, applied.PlanShape);
        Assert.Null(applied.ComposePath);
    }

    [Fact]
    public void TheInput_IsNeverChanged()
    {
        var raw = Raw();
        var before = DetectionJson.SerializeResult(raw);

        DetectionOverrides.Apply(raw,
        [
            Ov("web", SpecOverrideFields.Port, "8080"),
            Ov("web", SpecOverrideFields.Role, "server"),
            Ov("api", SpecOverrideFields.Deploy, "false"),
            Ov("gone", SpecOverrideFields.Port, "1"),
        ]);

        Assert.Equal(before, DetectionJson.SerializeResult(raw));
    }

    [Fact]
    public void TheOutput_DoesNotDependOnTheOrderOverridesArrive()
    {
        SpecOverride[] overrides =
        [
            Ov("web", SpecOverrideFields.Port, "8080"),
            Ov("web", SpecOverrideFields.Role, "server"),
            Ov("api", SpecOverrideFields.Deploy, "true"),
            Ov("gone", SpecOverrideFields.Port, "1"),
            Ov("api", SpecOverrideFields.Port, "x"),
            Ov("", SpecOverrideFields.Solution, "App.sln"),
        ];

        var forward = DetectionOverrides.Apply(Raw(), overrides);
        var backward = DetectionOverrides.Apply(Raw(), overrides.Reverse().ToList());

        Assert.Equal(DetectionJson.SerializeResult(forward), DetectionJson.SerializeResult(backward));
        Assert.Equal(DetectionJson.SerializeResult(forward), DetectionJson.SerializeResult(DetectionOverrides.Apply(Raw(), overrides)));
    }

    [Fact]
    public void ApplyingToAResultThatAlreadyCarriesOverrides_IsRefused()
    {
        // The contract is Detect(snapshot, overrides) == Apply(Detect(snapshot, []), overrides):
        // overrides go onto the override-free result once, never onto one already shaped by them.
        var shaped = Raw() with { OverridesApplied = [Ov("web", SpecOverrideFields.Port, "8080")] };

        Assert.Throws<ArgumentException>(() => DetectionOverrides.Apply(shaped, []));
    }
}
