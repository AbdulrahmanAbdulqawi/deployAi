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
    public void ASolutionChoice_WhereThereIsNoSuchQuestion_IsAQuestion_NotApplied()
    {
        var ov = Ov("", SpecOverrideFields.Solution, "src/App.sln");

        var applied = DetectionOverrides.Apply(Raw(), [ov]);

        var question = Assert.Single(applied.Ambiguities, a => a.Field == SpecOverrideFields.Solution);
        Assert.Contains("'src/App.sln'", question.Reason);
        Assert.DoesNotContain("not supported yet", question.Reason);
        Assert.Empty(applied.OverridesApplied);
    }

    // ---- questions answered through their alternatives (plan item 1.42) ----------------------

    private static Evidence AngularEv(string fact) => new("web/angular.json", fact, "test", EvidenceTiers.ExplicitConfig);

    /// <summary>Fixture 7's question on <c>web</c>: two Angular applications, each with what it sets.</summary>
    private static Ambiguity AngularQuestion(bool withAlternatives = true) => new(
        SpecOverrideFields.AngularProject,
        "web",
        ["admin", "shop"],
        "'web/angular.json' has 2 applications (admin, shop); which one deploys decides the output directory",
        withAlternatives
            ? new Dictionary<string, IReadOnlyList<CandidateValue>>
            {
                ["admin"] =
                [
                    new("web", SpecOverrideFields.OutputDirectory, "web/dist/admin/browser", AngularEv("project 'admin' builds to dist/admin")),
                    new("web", SpecOverrideFields.BuildCommand, "ng build admin", AngularEv("project 'admin' is an application")),
                ],
                ["shop"] =
                [
                    new("web", SpecOverrideFields.OutputDirectory, "web/dist/shop/browser", AngularEv("project 'shop' builds to dist/shop")),
                    new("web", SpecOverrideFields.BuildCommand, "ng build shop", AngularEv("project 'shop' is an application")),
                ],
            }
            : null);

    /// <summary>The fingerprint the service stores for <paramref name="chosen"/>: that candidate's evidence alone.</summary>
    private static string QuestionFingerprint(Ambiguity question, string chosen) =>
        EvidenceFingerprint.Compute(question.Alternatives![chosen].Select(v => v.Evidence));

    [Fact]
    public void AngularProject_SetsTheChosenApplicationsOutputAndBuildCommand_AsUserSet_AndClosesTheQuestion()
    {
        var question = AngularQuestion();
        var ov = Ov("web", SpecOverrideFields.AngularProject, "admin", QuestionFingerprint(question, "admin"));

        var applied = DetectionOverrides.Apply(Raw(question), [ov]);

        var web = Unit(applied, "web");
        Assert.Equal("web/dist/admin/browser", web.Build.OutputDirectory.Value);
        Assert.Equal(DetectionStatus.UserSet, web.Build.OutputDirectory.Status);
        Assert.False(web.Build.OutputDirectory.RepositoryChangedSinceChosen);
        Assert.Equal(["project 'admin' builds to dist/admin"], web.Build.OutputDirectory.Evidence.Select(e => e.Fact));
        Assert.Equal("ng build admin", web.Build.BuildCommand.Value);
        Assert.Equal(DetectionStatus.UserSet, web.Build.BuildCommand.Status);
        Assert.DoesNotContain(applied.Ambiguities, a => a.Field == SpecOverrideFields.AngularProject);
        Assert.Equal([ov], applied.OverridesApplied);
        // Nothing else about the unit moved.
        Assert.Equal(Json(Unit(Raw(), "web").Run), Json(web.Run));
        Assert.Equal(Json(Unit(Raw(), "web").Build.InstallCommand), Json(web.Build.InstallCommand));
    }

    [Fact]
    public void AngularProject_ChosenAgainstOtherEvidence_SaysTheRepositoryChanged()
    {
        var applied = DetectionOverrides.Apply(Raw(AngularQuestion()), [Ov("web", SpecOverrideFields.AngularProject, "shop", "stale")]);

        var web = Unit(applied, "web");
        Assert.Equal("web/dist/shop/browser", web.Build.OutputDirectory.Value);
        Assert.True(web.Build.OutputDirectory.RepositoryChangedSinceChosen);
        Assert.True(web.Build.BuildCommand.RepositoryChangedSinceChosen);
    }

    [Fact]
    public void AnEditToAnApplicationNotChosen_DoesNotSayTheRepositoryChanged()
    {
        // Review of 1.42: the fingerprint once covered every candidate, so editing the shop app's
        // outputPath told a user who chose admin that their choice rested on a changed repository.
        var chosenAgainst = AngularQuestion();
        var ov = Ov("web", SpecOverrideFields.AngularProject, "admin", QuestionFingerprint(chosenAgainst, "admin"));
        var shopEdited = chosenAgainst with
        {
            Alternatives = new Dictionary<string, IReadOnlyList<CandidateValue>>(chosenAgainst.Alternatives!)
            {
                ["shop"] =
                [
                    new("web", SpecOverrideFields.OutputDirectory, "web/build/shop", AngularEv("project 'shop' builds to build/shop")),
                    new("web", SpecOverrideFields.BuildCommand, "ng build shop", AngularEv("project 'shop' is an application")),
                ],
            },
        };

        var web = Unit(DetectionOverrides.Apply(Raw(shopEdited), [ov]), "web");

        Assert.Equal("web/dist/admin/browser", web.Build.OutputDirectory.Value);
        Assert.False(web.Build.OutputDirectory.RepositoryChangedSinceChosen);
        Assert.False(web.Build.BuildCommand.RepositoryChangedSinceChosen);
    }

    [Fact]
    public void AnExplicitFieldChoice_WinsOverWhatTheAngularProjectChoiceSets()
    {
        var applied = DetectionOverrides.Apply(Raw(AngularQuestion()),
        [
            Ov("web", SpecOverrideFields.OutputDirectory, "web/out"),
            Ov("web", SpecOverrideFields.AngularProject, "admin"),
        ]);

        var web = Unit(applied, "web");
        Assert.Equal("web/out", web.Build.OutputDirectory.Value);
        Assert.Equal("ng build admin", web.Build.BuildCommand.Value);
        Assert.Equal(2, applied.OverridesApplied.Count);
    }

    [Fact]
    public void AChoiceThatIsNotACandidate_StaysAQuestion_ThatSaysPickAgain()
    {
        var applied = DetectionOverrides.Apply(Raw(AngularQuestion()), [Ov("web", SpecOverrideFields.AngularProject, "storefront")]);

        var question = Assert.Single(applied.Ambiguities, a => a.Field == SpecOverrideFields.AngularProject);
        Assert.Equal(["admin", "shop"], question.Candidates);
        Assert.Contains("'storefront'", question.Reason);
        Assert.Contains("pick again", question.Reason);
        Assert.NotNull(question.Alternatives);
        Assert.Equal(Json(Unit(Raw(), "web").Build), Json(Unit(applied, "web").Build));
        Assert.Empty(applied.OverridesApplied);
    }

    [Fact]
    public void AQuestionWithNoAlternatives_ACachedResultFromBefore_StaysAQuestion()
    {
        var applied = DetectionOverrides.Apply(Raw(AngularQuestion(withAlternatives: false)),
            [Ov("web", SpecOverrideFields.AngularProject, "admin")]);

        var question = Assert.Single(applied.Ambiguities, a => a.Field == SpecOverrideFields.AngularProject);
        Assert.Equal(["admin", "shop"], question.Candidates);
        Assert.Contains("pick again", question.Reason);
        Assert.Equal(Json(Unit(Raw(), "web").Build), Json(Unit(applied, "web").Build));
        Assert.Empty(applied.OverridesApplied);
    }

    /// <summary>
    /// Two solutions in different folders share <c>shared/Api</c>; by default it belongs to
    /// <c>a/A.sln</c>, and choosing <c>b/B.sln</c> moves its workspace and build context.
    /// </summary>
    private static DetectionResult OverlappingSolutions()
    {
        Evidence Sln(string path) => new(path, $"{path} lists 'shared/Api/Api.csproj'", "test", EvidenceTiers.ExplicitConfig);
        var api = Deployable("shared/Api", UnitRole.Server);
        api = api with { Build = api.Build with { BuildContext = Str("a", "a/A.sln") } };
        return new DetectionResult(
            SnapshotFixture.DefaultSha,
            PipelineVersion: 5,
            Workspaces: [],
            Units: [UnitAt("shared/Api") with { Ecosystem = Ecosystem.DotNet, ManifestPath = "shared/Api/Api.csproj", WorkspaceRootPath = "a" }],
            Deployables: [api],
            Ambiguities:
            [
                new Ambiguity(SpecOverrideFields.Solution, "", ["a/A.sln", "b/B.sln"], "a/A.sln and b/B.sln share shared/Api",
                    new Dictionary<string, IReadOnlyList<CandidateValue>>
                    {
                        ["a/A.sln"] =
                        [
                            new("shared/Api", CandidateValue.WorkspaceRootField, "a", Sln("a/A.sln")),
                            new("shared/Api", SpecOverrideFields.BuildContext, "a", Sln("a/A.sln")),
                        ],
                        ["b/B.sln"] =
                        [
                            new("shared/Api", CandidateValue.WorkspaceRootField, "b", Sln("b/B.sln")),
                            new("shared/Api", SpecOverrideFields.BuildContext, "b", Sln("b/B.sln")),
                        ],
                    }),
            ],
            OverridesApplied: [],
            IsInconclusive: false,
            InconclusiveReasons: []);
    }

    [Fact]
    public void Solution_MovesTheSharedProjectsWorkspaceAndBuildContext_AndClosesTheQuestion()
    {
        var raw = OverlappingSolutions();
        var ov = Ov("", SpecOverrideFields.Solution, "b/B.sln", QuestionFingerprint(raw.Ambiguities[0], "b/B.sln"));

        var applied = DetectionOverrides.Apply(raw, [ov]);

        var api = Unit(applied, "shared/Api");
        Assert.Equal("b", api.Build.BuildContext.Value);
        Assert.Equal(DetectionStatus.UserSet, api.Build.BuildContext.Status);
        Assert.False(api.Build.BuildContext.RepositoryChangedSinceChosen);
        Assert.Equal("b", Assert.Single(applied.Units).WorkspaceRootPath);
        Assert.DoesNotContain(applied.Ambiguities, a => a.Field == SpecOverrideFields.Solution);
        Assert.Equal([ov], applied.OverridesApplied);
        Assert.Equal("a", Assert.Single(raw.Units).WorkspaceRootPath);
    }

    [Fact]
    public void Solution_ThatIsNotACandidate_StaysAQuestion()
    {
        var raw = OverlappingSolutions();

        var applied = DetectionOverrides.Apply(raw, [Ov("", SpecOverrideFields.Solution, "c/C.sln")]);

        var question = Assert.Single(applied.Ambiguities, a => a.Field == SpecOverrideFields.Solution);
        Assert.Equal(["a/A.sln", "b/B.sln"], question.Candidates);
        Assert.Contains("pick again", question.Reason);
        Assert.Equal("a", Unit(applied, "shared/Api").Build.BuildContext.Value);
        Assert.Equal("a", Assert.Single(applied.Units).WorkspaceRootPath);
        Assert.Empty(applied.OverridesApplied);
    }

    [Fact]
    public void DetectWithAnAngularProjectChoice_IsApplyOverTheOverrideFreeResult()
    {
        var snapshot = NodeFrameworkDetectorTests.Fixture7();
        var pipeline = new DeployAI.Infrastructure.Detection.DetectionPipeline();
        var raw = pipeline.Detect(snapshot, []);
        var question = Assert.Single(raw.Ambiguities, a => a.Field == SpecOverrideFields.AngularProject);
        SpecOverride[] overrides = [Ov("", SpecOverrideFields.AngularProject, "backoffice", QuestionFingerprint(question, "backoffice"))];

        var result = pipeline.Detect(snapshot, overrides);

        Assert.Equal(DetectionJson.SerializeResult(DetectionOverrides.Apply(raw, overrides)), DetectionJson.SerializeResult(result));
        var site = Assert.Single(result.Deployables);
        Assert.Equal("dist/backoffice/browser", site.Build.OutputDirectory.Value);
        Assert.Equal(DetectionStatus.UserSet, site.Build.OutputDirectory.Status);
        Assert.False(site.Build.OutputDirectory.RepositoryChangedSinceChosen);
        Assert.Equal("npm exec -- ng build backoffice", site.Build.BuildCommand.Value);
        Assert.Equal(overrides, result.OverridesApplied);
        Assert.DoesNotContain(result.Ambiguities, a => a.Field == SpecOverrideFields.AngularProject);
    }

    [Fact]
    public void DetectWithASolutionChoice_IsApplyOverTheOverrideFreeResult()
    {
        var snapshot = DotnetWorkspaceMapperTests.Fixture12DisjointOverlap();
        var pipeline = new DeployAI.Infrastructure.Detection.DetectionPipeline();
        var raw = pipeline.Detect(snapshot, []);
        var question = Assert.Single(raw.Ambiguities, a => a.Field == SpecOverrideFields.Solution);
        SpecOverride[] overrides = [Ov(question.UnitPath, SpecOverrideFields.Solution, "b/B.sln", QuestionFingerprint(question, "b/B.sln"))];

        var result = pipeline.Detect(snapshot, overrides);

        Assert.Equal(DetectionJson.SerializeResult(DetectionOverrides.Apply(raw, overrides)), DetectionJson.SerializeResult(result));
        Assert.Equal("a", raw.Units.Single(u => u.AppRoot == "shared/Domain").WorkspaceRootPath);
        Assert.Equal("b", result.Units.Single(u => u.AppRoot == "shared/Domain").WorkspaceRootPath);
        Assert.Equal(overrides, result.OverridesApplied);
        Assert.DoesNotContain(result.Ambiguities, a => a.Field == SpecOverrideFields.Solution);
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

    // ---- set-time fingerprint (plan item 1.24) ----------------------------------------------

    /// <summary>
    /// A deployable whose every field rests on its own evidence, so a field mapped to the wrong
    /// <see cref="DetectedValue{T}"/> gives a different fingerprint rather than an equal one by accident.
    /// </summary>
    private static DeployableUnit DistinctDeployable(string appRoot)
    {
        DetectedValue<string> S(string field, string value) =>
            DetectedValue<string>.Detected(value, 0.8, Ev(appRoot + "/" + field, field + " evidence"));
        return new DeployableUnit(
            appRoot,
            UnitRole.Server,
            S(SpecOverrideFields.Framework, "express"),
            DetectedValue<string>.Defaulted("20", "no engines field"),
            new DetectedBuild(
                DetectedValue<Builder>.Detected(Builder.Static, 0.9, Ev(appRoot + "/builder", "builder evidence")),
                S(SpecOverrideFields.BuildContext, appRoot),
                S(SpecOverrideFields.WorkingDirectory, appRoot),
                S(SpecOverrideFields.InstallCommand, "npm ci"),
                S(SpecOverrideFields.BuildCommand, "npm run build"),
                S(SpecOverrideFields.OutputDirectory, appRoot + "/dist"),
                S(SpecOverrideFields.DockerfilePath, appRoot + "/Dockerfile")),
            new DetectedRun(
                S(SpecOverrideFields.StartCommand, "node server.js"),
                DetectedValue<int>.Detected(3000, 0.8, Ev(appRoot + "/" + SpecOverrideFields.Port, "port evidence")),
                S(SpecOverrideFields.HealthPath, "/health")),
            0.6);
    }

    private static DetectionResult DistinctRaw() => Raw() with
    {
        Deployables = [Deployable("web"), DistinctDeployable("api")],
        Ambiguities = [],
    };

    public static TheoryData<string, string> SettableFields() => new()
    {
        { SpecOverrideFields.Framework, "fastify" },
        { SpecOverrideFields.BuildContext, "." },
        { SpecOverrideFields.WorkingDirectory, "api/src" },
        { SpecOverrideFields.InstallCommand, "pnpm install" },
        { SpecOverrideFields.BuildCommand, "pnpm build" },
        { SpecOverrideFields.OutputDirectory, "api/out" },
        { SpecOverrideFields.DockerfilePath, "api/Dockerfile.prod" },
        { SpecOverrideFields.StartCommand, "node dist/main.js" },
        { SpecOverrideFields.Port, "8080" },
        { SpecOverrideFields.HealthPath, "/healthz" },
        { SpecOverrideFields.Role, "worker" },
        { SpecOverrideFields.Deploy, "true" },
    };

    [Theory]
    [MemberData(nameof(SettableFields))]
    public void TheFingerprintStoredAtSetTime_IsTheOneApplyCompares(string field, string value)
    {
        // The service fingerprints EvidenceFor(the deployable, field) when the user chooses; Apply
        // compares against the DetectedValue it hands OverrideApplication. Two separate field-to-value
        // maps would drift, and every choice would then read "your repository changed" forever.
        var raw = DistinctRaw();
        var fingerprint = EvidenceFingerprint.Compute(DetectionOverrides.EvidenceFor(Unit(raw, "api"), field));
        var ov = Ov("api", field, value, fingerprint);

        var applied = DetectionOverrides.Apply(raw, [ov]);

        Assert.Equal([ov], applied.OverridesApplied);
        var api = Unit(applied, "api");
        var state = DetectionOverrides.FieldState(api, field);
        if (field is not (SpecOverrideFields.Role or SpecOverrideFields.Deploy))
        {
            Assert.False(state.RepositoryChangedSinceChosen);
            Assert.Equal(DetectionStatus.UserSet, state.Status);
        }

        // The list reads the applied result, the set reads detection: both must see the same evidence.
        Assert.Equal(fingerprint, EvidenceFingerprint.Compute(DetectionOverrides.EvidenceFor(api, field)));
    }

    [Theory]
    [MemberData(nameof(SettableFields))]
    public void EvidenceFor_IsTheEvidenceOfTheFieldItNames(string field, string value)
    {
        _ = value;
        var evidence = DetectionOverrides.EvidenceFor(DistinctDeployable("api"), field);

        if (field is SpecOverrideFields.Role or SpecOverrideFields.Deploy)
            // Neither carries evidence of its own on a DeployableUnit; ApplyRole and ApplyDeploy
            // compare against exactly this, through EvidenceFor.
            Assert.Empty(evidence);
        else
            Assert.Equal(new[] { "api/" + field }, evidence.Select(e => e.Path).ToArray());
    }

    [Fact]
    public void AFingerprintFromOtherEvidence_IsFlaggedThroughFieldState()
    {
        var raw = DistinctRaw();
        var stale = EvidenceFingerprint.Compute([Ev("api/port", "listen(4000)")]);

        var applied = DetectionOverrides.Apply(raw, [Ov("api", SpecOverrideFields.Port, "8080", stale)]);

        var state = DetectionOverrides.FieldState(Unit(applied, "api"), SpecOverrideFields.Port);
        Assert.True(state.RepositoryChangedSinceChosen);
        Assert.Equal(DetectionStatus.UserSet, state.Status);
    }

    [Theory]
    [InlineData(SpecOverrideFields.Port, "8080", true)]
    [InlineData(SpecOverrideFields.Port, "0", false)]
    [InlineData(SpecOverrideFields.Port, "65536", false)]
    [InlineData(SpecOverrideFields.Port, "http", false)]
    [InlineData(SpecOverrideFields.Role, "server", true)]
    [InlineData(SpecOverrideFields.Role, "Website", true)]
    [InlineData(SpecOverrideFields.Role, "1", false)]
    [InlineData(SpecOverrideFields.Role, "database", false)]
    [InlineData(SpecOverrideFields.Deploy, "false", true)]
    [InlineData(SpecOverrideFields.Deploy, "yes", false)]
    [InlineData(SpecOverrideFields.StartCommand, "node server.js", true)]
    [InlineData("colour", "blue", false)]
    [InlineData(SpecOverrideFields.Solution, "App.sln", true)]
    [InlineData(SpecOverrideFields.AngularProject, "admin", true)]
    [InlineData(SpecOverrideFields.AngularProject, "  ", false)]
    public void TryValidate_UsesTheParsersApplyUses(string field, string value, bool valid)
    {
        var ok = DetectionOverrides.TryValidate(field, value, out var error);

        Assert.Equal(valid, ok);
        if (valid)
            Assert.Null(error);
        else
            Assert.False(string.IsNullOrWhiteSpace(error));
    }

    /// <summary>
    /// A health path and a release command are typed into the settings panel (plan item 2.16), and a
    /// UserSet health path is what decides whether a Nixpacks or user-Dockerfile release waits for the
    /// app (plan item 2.7). A path without its slash, or a command split over lines, would be stored and
    /// handed to Coolify as written, so they are refused where every caller validates.
    /// </summary>
    [Theory]
    [InlineData(SpecOverrideFields.HealthPath, "/healthz", true)]
    [InlineData(SpecOverrideFields.HealthPath, "/api/v1/health", true)]
    [InlineData(SpecOverrideFields.HealthPath, "healthz", false)]
    [InlineData(SpecOverrideFields.HealthPath, "/a b", false)]
    [InlineData(SpecOverrideFields.HealthPath, "/a\tb", false)]
    [InlineData(SpecOverrideFields.ReleaseCommand, "npx prisma migrate deploy", true)]
    [InlineData(SpecOverrideFields.ReleaseCommand, "npm run migrate\nrm -rf /", false)]
    [InlineData(SpecOverrideFields.ReleaseCommand, "npm run migrate\r", false)]
    public void TryValidate_RefusesAHealthPathOrReleaseCommandTheReleaseCouldNotUse(string field, string value, bool valid)
    {
        value = value.Replace("\\t", "\t").Replace("\\n", "\n").Replace("\\r", "\r");

        var ok = DetectionOverrides.TryValidate(field, value, out var error);

        Assert.Equal(valid, ok);
        if (valid)
            Assert.Null(error);
        else
            Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void TryValidate_AHealthPathWithoutItsSlash_SaysHowToWriteIt()
    {
        Assert.False(DetectionOverrides.TryValidate(SpecOverrideFields.HealthPath, "healthz", out var error));
        Assert.Equal("'healthz' cannot be used for healthPath: start it with /, like /healthz.", error);
    }

    [Fact]
    public void TryValidate_AHealthPathOrReleaseCommandTooLong_IsRefused()
    {
        Assert.True(DetectionOverrides.TryValidate(SpecOverrideFields.HealthPath, "/" + new string('a', 199), out _));
        Assert.False(DetectionOverrides.TryValidate(SpecOverrideFields.HealthPath, "/" + new string('a', 200), out _));
        Assert.True(DetectionOverrides.TryValidate(SpecOverrideFields.ReleaseCommand, new string('a', 500), out _));
        Assert.False(DetectionOverrides.TryValidate(SpecOverrideFields.ReleaseCommand, new string('a', 501), out var error));
        Assert.Contains("500", error);
    }

    [Fact]
    public void TryValidate_AMultiLineReleaseCommand_SaysItMustBeOneLine()
    {
        Assert.False(DetectionOverrides.TryValidate(SpecOverrideFields.ReleaseCommand, "npm run migrate\nnpm run seed", out var error));
        Assert.Contains("one line", error);
    }

    // Review of 2.16: the refusal quoted the whole value, and the settings panel shows it under the
    // field, so a 501-character or multi-line release command came back in full as its own error.
    [Fact]
    public void TryValidate_QuotesOnlyTheStartOfALongOrMultiLineValue()
    {
        Assert.False(DetectionOverrides.TryValidate(SpecOverrideFields.ReleaseCommand, new string('a', 501), out var longError));
        Assert.StartsWith("'" + new string('a', 40) + "…' cannot be used for releaseCommand:", longError);
        Assert.True(longError!.Length < 160, longError);

        Assert.False(DetectionOverrides.TryValidate(SpecOverrideFields.ReleaseCommand, "npm run migrate\nrm -rf /", out var multiLineError));
        Assert.DoesNotContain('\n', multiLineError!);
        Assert.DoesNotContain("rm -rf", multiLineError);
        Assert.StartsWith("'npm run migrate…' cannot be used for releaseCommand:", multiLineError);
    }

    [Fact]
    public void AngularProject_IsAFieldAChoiceCanBeMadeFor()
    {
        Assert.Contains(SpecOverrideFields.AngularProject, SpecOverrideFields.All);
        Assert.Equal(SpecOverrideFields.AngularProject, DeployAI.Infrastructure.Detection.Frameworks.NodeFrameworkDetector.AngularProjectField);
    }

    private static string Json<T>(T value) => System.Text.Json.JsonSerializer.Serialize(value, DetectionJson.Options);
}
