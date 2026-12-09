using DeployAI.Core.Deployments;
using DeployAI.Core.Detection;

namespace DeployAI.Tests.Detection;

/// <summary>
/// The contracts every Phase 1 detector is written against (doc 14 DD-2..DD-5).
///
/// Two of them exist because of specific failures. The path form is D17 in
/// <c>docs/research/deployat-current-detection.md</c>: one Vite app's output directory was spelled
/// <c>dist/web</c>, <c>dist</c> and the provider's fallback by three components, and Coolify was sent
/// the wrong one. <see cref="RepositorySnapshot.Lookup"/> is the standing rule that "found nothing" and
/// "could not look" are different answers: before it, a truncated tree listing read as a repository
/// with no Dockerfile in it.
/// </summary>
public class DetectionContractsTests
{
    private static Evidence Ev(string path, string fact, string detector = "test", int tier = EvidenceTiers.OwnManifest) =>
        new(path, fact, detector, tier);

    // ---- RepositoryPath -------------------------------------------------------------------------

    [Theory]
    [InlineData("/client/", "client")]
    [InlineData("./a//b", "a/b")]
    [InlineData("a\\b", "a/b")]
    [InlineData("", "")]
    [InlineData(null, "")]
    [InlineData("/", "")]
    [InlineData(".", "")]
    [InlineData("web/./dist/", "web/dist")]
    [InlineData("..", null)]
    [InlineData("a/../b", null)]
    [InlineData("a\\..\\b", null)]
    public void Normalize_ProducesTheContractForm(string? input, string? expected)
    {
        Assert.Equal(expected, RepositoryPath.Normalize(input));
    }

    [Fact]
    public void Parent_Combine_IsUnder_AreSegmentAware()
    {
        Assert.Equal("web", RepositoryPath.Parent("web/package.json"));
        Assert.Equal("", RepositoryPath.Parent("package.json"));
        Assert.Null(RepositoryPath.Parent(""));

        // D17: a Vite app at web/ builds to web/dist, never dist/web.
        Assert.Equal("web/dist", RepositoryPath.Combine("web", "dist"));
        Assert.Equal("web/dist", RepositoryPath.Combine("/web/", "./dist/"));
        Assert.Equal("dist", RepositoryPath.Combine("", "dist"));
        Assert.Null(RepositoryPath.Combine("web", "../secrets"));

        Assert.True(RepositoryPath.IsUnder("web/src/main.ts", "web"));
        Assert.True(RepositoryPath.IsUnder("web", "web"));
        Assert.True(RepositoryPath.IsUnder("anything", ""));
        Assert.False(RepositoryPath.IsUnder("webapp/x", "web"));
        Assert.False(RepositoryPath.IsUnder("web", "web/src"));

        Assert.Equal("package.json", RepositoryPath.FileName("apps/web/package.json"));
        Assert.Equal("", RepositoryPath.FileName(""));
    }

    [Fact]
    public void RelativeTo_IsSegmentAware_AndRefusesAPathOutsideTheDirectory()
    {
        // D7: the publish path is the project file below the working directory, never a folder-name guess.
        Assert.Equal("src/Api/Api.csproj", RepositoryPath.RelativeTo("src/Api/Api.csproj", ""));
        Assert.Equal("Api/Api.csproj", RepositoryPath.RelativeTo("src/Api/Api.csproj", "src"));
        Assert.Equal("Api.csproj", RepositoryPath.RelativeTo("/src/Api/Api.csproj", "src/Api/"));
        Assert.Equal("", RepositoryPath.RelativeTo("src/Api", "src/Api"));
        Assert.Null(RepositoryPath.RelativeTo("srcx/Api.csproj", "src"));
        Assert.Null(RepositoryPath.RelativeTo("src/Api.csproj", "tests"));
        Assert.Null(RepositoryPath.RelativeTo("src/../x", ""));
    }

    // ---- PathIndex ------------------------------------------------------------------------------

    [Fact]
    public void PathIndex_InfersParents_AndAnswersChildrenAndFilesNamedAtDepthFour()
    {
        var index = new PathIndex(
        [
            new PathEntry("apps/web/src/app/package.json", PathEntryKind.File, 10),
            new PathEntry("apps/api/package.json", PathEntryKind.File, 20),
            new PathEntry("package.json", PathEntryKind.File),
            new PathEntry("/apps/web/README.md", PathEntryKind.File),
            new PathEntry("vendor/lib", PathEntryKind.Submodule),
        ]);

        Assert.Equal(PathEntryKind.Directory, index.KindOf("apps"));
        Assert.Equal(PathEntryKind.Directory, index.KindOf("apps/web/src/app"));
        Assert.Equal(PathEntryKind.Directory, index.KindOf("vendor"));
        Assert.Equal(PathEntryKind.Submodule, index.KindOf("vendor/lib"));
        Assert.True(index.Contains(""));
        Assert.True(index.Contains("apps/web/README.md"));
        Assert.False(index.Contains("Apps/web/README.md")); // case-sensitive, like git
        Assert.Null(index.KindOf("apps/missing"));

        Assert.Equal(["apps", "package.json", "vendor"], index.Children("").Select(e => e.Path));
        Assert.Equal(["apps/web/README.md", "apps/web/src"], index.Children("apps/web").Select(e => e.Path));
        Assert.Equal(["apps/api", "apps/web"], index.ChildDirectories("apps").Select(e => e.Path));
        Assert.Equal(["apps/web/src/app/package.json"], index.Children("apps/web/src/app").Select(e => e.Path));

        Assert.Equal(
            ["apps/api/package.json", "apps/web/src/app/package.json", "package.json"],
            index.FilesNamed("package.json").Select(e => e.Path));
        Assert.Equal(
            ["apps/web/README.md", "apps/web/src/app/package.json"],
            index.FilesUnder("apps/web").Select(e => e.Path));
        Assert.Equal(4, index.Files.Count);
        Assert.Equal(
            ["apps", "apps/api", "apps/web", "apps/web/src", "apps/web/src/app", "vendor"],
            index.Directories.Select(e => e.Path));
        Assert.Equal(10, index.Entries.Single(e => e.Path == "apps/web/src/app/package.json").Size);
    }

    // ---- RepositorySnapshot.Lookup --------------------------------------------------------------

    [Fact]
    public void Lookup_MissingPathInACompleteTree_IsAbsent()
    {
        var snapshot = SnapshotFixture.Repo("o/r").File("package.json", "{}").Build();

        Assert.Equal(PathState.Absent, snapshot.Lookup("Dockerfile"));
        Assert.Equal(PathState.Absent, snapshot.Lookup("web/Dockerfile"));
        Assert.Equal(PathState.Directory, snapshot.Lookup(""));
    }

    [Fact]
    public void Lookup_MissingPathUnderATruncatedSubtree_IsUnreadable_NotAbsent()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", "{}")
            .Dir("apps/web")
            .Truncated("apps")
            .Build();

        Assert.Equal(PathState.Unreadable, snapshot.Lookup("apps/web/Dockerfile"));
        Assert.Equal(PathState.Unreadable, snapshot.Lookup("apps/api"));
        Assert.Equal(PathState.Absent, snapshot.Lookup("server/Dockerfile"));
        Assert.Equal(PathState.Directory, snapshot.Lookup("apps/web"));
    }

    [Fact]
    public void Lookup_AnyMissingPathInAWhollyTruncatedTree_IsUnreadable()
    {
        var snapshot = SnapshotFixture.Repo("o/r").File("package.json", "{}").Truncated().Build();

        Assert.Equal(PathState.Unreadable, snapshot.Lookup("Dockerfile"));
        Assert.Equal(PathState.FileRead, snapshot.Lookup("package.json"));
    }

    [Fact]
    public void Lookup_PathUnderASubmodule_IsUnreadable()
    {
        var snapshot = SnapshotFixture.Repo("o/r").Submodule("libs/shared").Build();

        Assert.Equal(PathState.Unreadable, snapshot.Lookup("libs/shared"));
        Assert.Equal(PathState.Unreadable, snapshot.Lookup("libs/shared/package.json"));
        Assert.Equal(PathState.Directory, snapshot.Lookup("libs"));
        Assert.Equal(PathState.Absent, snapshot.Lookup("libs/other/package.json"));
    }

    [Fact]
    public void Lookup_Files_AreReadNotReadOrUnreadable()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("web/package.json", """{"name":"web"}""")
            .Path("web/src/main.ts", 120)
            .Path("web/assets/logo.png", 9000)
            .Unreadable("web/assets/logo.png", UnreadableReason.Binary)
            .Path("api/big.lock", 50_000_000)
            .Unreadable("api/big.lock", UnreadableReason.TooLarge)
            .Build();

        Assert.Equal(PathState.FileRead, snapshot.Lookup("web/package.json"));
        Assert.Equal(PathState.FileRead, snapshot.Lookup("/web/package.json"));
        Assert.Equal(PathState.FileNotRead, snapshot.Lookup("web/src/main.ts"));
        Assert.Equal(PathState.Unreadable, snapshot.Lookup("web/assets/logo.png"));
        Assert.Equal(PathState.Unreadable, snapshot.Lookup("api/big.lock"));

        Assert.True(snapshot.TryReadText("./web/package.json", out var text));
        Assert.Equal("""{"name":"web"}""", text);
        Assert.False(snapshot.TryReadText("web/src/main.ts", out _));
        Assert.False(snapshot.TryReadText("nowhere", out _));
    }

    // ---- DetectedValue --------------------------------------------------------------------------

    [Fact]
    public void Detected_WithoutEvidence_IsRefused()
    {
        Assert.Throws<ArgumentException>(() => DetectedValue<string>.Detected("next", 0.9));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Inconclusive_WithoutReason_IsRefused(string? reason)
    {
        Assert.ThrowsAny<ArgumentException>(() => DetectedValue<string>.Inconclusive(reason!));
    }

    [Fact]
    public void Factories_SetStatusValueAndReason()
    {
        var ev = Ev("web/package.json", "depends on next@14");

        var detected = DetectedValue<string>.Detected("next", 0.9, ev);
        Assert.Equal(DetectionStatus.Detected, detected.Status);
        Assert.Equal("next", detected.Value);
        Assert.Equal(0.9, detected.Confidence);
        Assert.Equal([ev], detected.Evidence);
        Assert.False(detected.RepositoryChangedSinceChosen);

        var defaulted = DetectedValue<int>.Defaulted(3000, "no port in code; Node default");
        Assert.Equal(DetectionStatus.Defaulted, defaulted.Status);
        Assert.Equal(3000, defaulted.Value);
        Assert.Equal("no port in code; Node default", defaulted.Reason);

        var inconclusive = DetectedValue<string>.Inconclusive("package.json could not be read", ev);
        Assert.Equal(DetectionStatus.Inconclusive, inconclusive.Status);
        Assert.Null(inconclusive.Value);
        Assert.Equal("package.json could not be read", inconclusive.Reason);

        var notApplicable = DetectedValue<string>.NotApplicable("static site has no start command");
        Assert.Equal(DetectionStatus.NotApplicable, notApplicable.Status);
        Assert.Null(notApplicable.Value);

        var userSet = DetectedValue<string>.UserSet("vite", [ev], changedSinceChosen: true);
        Assert.Equal(DetectionStatus.UserSet, userSet.Status);
        Assert.Equal("vite", userSet.Value);
        Assert.True(userSet.RepositoryChangedSinceChosen);
    }

    // ---- EvidenceFingerprint --------------------------------------------------------------------

    [Fact]
    public void Fingerprint_IsOrderIndependent_IgnoresDetectorAndTier_AndChangesWithAFact()
    {
        var a = Ev("web/package.json", "depends on next@14");
        var b = Ev("web/next.config.js", "exists", tier: EvidenceTiers.ConfigFileOnly);

        var forward = EvidenceFingerprint.Compute([a, b]);
        var backward = EvidenceFingerprint.Compute([b, a, a]);
        Assert.Equal(forward, backward);
        Assert.Matches("^[0-9a-f]{64}$", forward);

        var renamedDetector = EvidenceFingerprint.Compute([a with { Detector = "renamed", Tier = 1 }, b]);
        Assert.Equal(forward, renamedDetector);

        var changedFact = EvidenceFingerprint.Compute([a with { Fact = "depends on next@15" }, b]);
        Assert.NotEqual(forward, changedFact);

        var changedPath = EvidenceFingerprint.Compute([a with { Path = "apps/web/package.json" }, b]);
        Assert.NotEqual(forward, changedPath);

        Assert.Equal(forward, DetectedValue<string>.Detected("next", 1, b, a).Fingerprint());
    }

    [Fact]
    public void Fingerprint_APathAndFactSplitDifferentlyAtANewline_HashDifferently()
    {
        // Path and fact used to be joined with a raw newline, so ("a\nb", "c") and ("a", "b\nc") both
        // hashed the text "a\nb\nc\n": two different repositories, one fingerprint.
        var left = EvidenceFingerprint.Compute([Ev("a\nb", "c")]);
        var right = EvidenceFingerprint.Compute([Ev("a", "b\nc")]);

        Assert.NotEqual(left, right);
    }

    [Fact]
    public void Fingerprint_TwoFactsAndOneFactContainingBoth_HashDifferently()
    {
        // The same collision across set sizes: two lines, and one fact whose text spells both.
        var two = EvidenceFingerprint.Compute([Ev("a", "b"), Ev("c", "d")]);
        var one = EvidenceFingerprint.Compute([Ev("a", "b\nc\nd")]);

        Assert.NotEqual(two, one);
    }

    [Fact]
    public void Fingerprint_OrderAndDuplicates_StillDoNotMatter()
    {
        var a = Ev("a\nb", "c");
        var b = Ev("a", "b\nc");

        Assert.Equal(EvidenceFingerprint.Compute([a, b]), EvidenceFingerprint.Compute([b, a, b, a]));
    }

    [Fact]
    public void Fingerprint_OfAFixedSet_IsThisExactValue()
    {
        // Pinned so that changing the encoding is a decision someone makes, not a side effect: every
        // stored override's fingerprint was computed with it, and a different hash tells every user
        // with an override that their repository changed.
        var fingerprint = EvidenceFingerprint.Compute(
        [
            Ev("web/package.json", "depends on next@14"),
            Ev("web/next.config.js", "exists", tier: EvidenceTiers.ConfigFileOnly),
        ]);

        Assert.Equal("e7cf88eecb4a9ea8d8ecd932fbbe020a93574dc0241d14c766357a762ab828a0", fingerprint);
    }

    // ---- OverrideApplication --------------------------------------------------------------------

    private static SpecOverride Override(string value, string fingerprint) =>
        new("web", SpecOverrideFields.Port, value, fingerprint, "user-1", DateTimeOffset.UnixEpoch);

    [Fact]
    public void Apply_WithNoOverride_ReturnsTheDetectedValueUnchanged()
    {
        var detected = DetectedValue<int>.Detected(3000, 0.8, Ev("web/server.js", "listen(3000)"));

        var applied = OverrideApplication.Apply(detected, null, int.Parse);

        Assert.Same(detected, applied);
    }

    [Fact]
    public void Apply_WithSameFingerprint_IsUserSet_NotFlagged()
    {
        var ev = Ev("web/server.js", "listen(3000)");
        var detected = DetectedValue<int>.Detected(3000, 0.8, ev);

        var applied = OverrideApplication.Apply(detected, Override("8080", detected.Fingerprint()), int.Parse);

        Assert.Equal(DetectionStatus.UserSet, applied.Status);
        Assert.Equal(8080, applied.Value);
        Assert.False(applied.RepositoryChangedSinceChosen);
        Assert.Equal([ev], applied.Evidence);
    }

    [Fact]
    public void Apply_WithDifferentFingerprint_KeepsTheOverride_AndFlagsTheChange()
    {
        var chosenAgainst = DetectedValue<int>.Detected(3000, 0.8, Ev("web/server.js", "listen(3000)"));
        var now = DetectedValue<int>.Detected(4000, 0.8, Ev("web/server.js", "listen(4000)"));

        var applied = OverrideApplication.Apply(now, Override("8080", chosenAgainst.Fingerprint()), int.Parse);

        Assert.Equal(DetectionStatus.UserSet, applied.Status);
        Assert.Equal(8080, applied.Value);
        Assert.True(applied.RepositoryChangedSinceChosen);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("99999999999")]
    [InlineData("")]
    public void Apply_WithAStoredValueThatNoLongerParses_IsInconclusive_NamingTheValueAndTheField(string stored)
    {
        // A stored choice outlives the parser that read it. Throwing here would fail the whole detection
        // for one stale field; returning the detected value would silently drop the user's choice.
        var ev = Ev("web/server.js", "listen(3000)");
        var detected = DetectedValue<int>.Detected(3000, 0.8, ev);

        var applied = OverrideApplication.Apply(detected, Override(stored, detected.Fingerprint()), int.Parse);

        Assert.Equal(DetectionStatus.Inconclusive, applied.Status);
        Assert.Equal(0, applied.Value);
        Assert.Contains($"'{stored}'", applied.Reason);
        Assert.Contains(SpecOverrideFields.Port, applied.Reason);
        Assert.Contains("choose again", applied.Reason);
        Assert.Equal([ev], applied.Evidence);
    }

    [Fact]
    public void Apply_AParserThatThrowsSomethingElse_StillThrows()
    {
        // Only the exceptions a parser raises for a bad value are a stale choice; a bug is not.
        var detected = DetectedValue<int>.Detected(3000, 0.8, Ev("web/server.js", "listen(3000)"));

        Assert.Throws<NullReferenceException>(() =>
            OverrideApplication.Apply<int>(detected, Override("1", ""), _ => throw new NullReferenceException()));
    }

    // ---- SpecOverrideFields ---------------------------------------------------------------------

    [Fact]
    public void Deploy_IsAFieldAnOverrideCanTarget()
    {
        Assert.Equal("deploy", SpecOverrideFields.Deploy);
        Assert.Contains(SpecOverrideFields.Deploy, SpecOverrideFields.All);
        Assert.Equal(SpecOverrideFields.All.Count, SpecOverrideFields.All.Distinct(StringComparer.Ordinal).Count());
    }

    // ---- RepositorySnapshotRequest --------------------------------------------------------------

    [Fact]
    public void SnapshotRequest_ToString_NeverPrintsTheToken()
    {
        // A record prints every member, so a request logged whole, interpolated into an exception
        // message or shown in a debugger tooltip carried the user's GitHub token with it.
        var request = new RepositorySnapshotRequest("gho_secret123", "acme", "shop", "main");

        var printed = request.ToString();

        Assert.DoesNotContain("gho_secret123", printed);
        Assert.Contains("acme", printed);
        Assert.Contains("shop", printed);
        Assert.Contains("main", printed);
        Assert.Equal("RepositorySnapshotRequest { Owner = acme, Repo = shop, GitRef = main, AccessToken = *** }", printed);
        // Printed as a member of something else, too: the outer ToString calls this one.
        Assert.DoesNotContain("gho_secret123", $"{new { Request = request }}");
    }

    [Fact]
    public void SnapshotRequest_Equality_StillIncludesTheToken()
    {
        var request = new RepositorySnapshotRequest("gho_a", "acme", "shop", "main");

        Assert.Equal(request, new RepositorySnapshotRequest("gho_a", "acme", "shop", "main"));
        Assert.NotEqual(request, request with { AccessToken = "gho_b" });
    }

    // ---- UnitRoles ------------------------------------------------------------------------------

    [Fact]
    public void UnitRoles_MapOnlyTheRolesThatDeploy()
    {
        Assert.Equal(DeploymentPartRoles.Website, UnitRoles.ToDeploymentPartRole(UnitRole.Website));
        Assert.Equal(DeploymentPartRoles.Server, UnitRoles.ToDeploymentPartRole(UnitRole.Server));
        Assert.Null(UnitRoles.ToDeploymentPartRole(UnitRole.Worker));
        Assert.Null(UnitRoles.ToDeploymentPartRole(UnitRole.Job));
    }

    // ---- DetectionJson --------------------------------------------------------------------------

    [Fact]
    public void Snapshot_RoundTripsThroughJson()
    {
        var snapshot = SnapshotFixture.Repo("acme/shop")
            .At("fedcba9876543210fedcba9876543210fedcba98")
            .File("web/package.json", """{"name":"web","scripts":{"build":"vite build"}}""")
            .Path("web/src/main.ts", 120)
            .Dir("docs")
            .Submodule("libs/shared")
            .Unreadable("web/logo.png", UnreadableReason.Binary, "not utf-8")
            .Truncated("vendor")
            .Requests(7)
            .Build();

        var json = DetectionJson.SerializeSnapshot(snapshot);
        var back = DetectionJson.DeserializeSnapshot(json);

        Assert.NotNull(back);
        Assert.Equal("acme", back!.Owner);
        Assert.Equal("shop", back.Repo);
        Assert.Equal("main", back.RequestedRef);
        Assert.Equal(snapshot.CommitSha, back.CommitSha);
        Assert.True(back.Truncated);
        Assert.Equal(7, back.RequestsSpent);
        Assert.Equal(snapshot.TakenAt, back.TakenAt);
        Assert.Equal(snapshot.Tree.Entries, back.Tree.Entries);
        Assert.Equal(snapshot.Unreadable, back.Unreadable);
        Assert.Equal(snapshot.Files["web/package.json"], back.Files["web/package.json"]);
        Assert.Equal(PathState.Unreadable, back.Lookup("vendor/x"));
        Assert.Equal(PathState.Unreadable, back.Lookup("libs/shared/package.json"));

        Assert.Contains("\"TreeTruncated\"", json);
        Assert.Contains("\"Submodule\"", json);
        Assert.Contains("\"commitSha\"", json);
        Assert.DoesNotContain("\n", json);
    }

    [Fact]
    public void DetectionResult_RoundTripsThroughJson_WithEveryEnumAsAString()
    {
        var ev = Ev("web/package.json", "depends on vite@5");
        var result = new DetectionResult(
            CommitSha: SnapshotFixture.DefaultSha,
            PipelineVersion: 1,
            Workspaces:
            [
                new WorkspaceRoot("", Ecosystem.Node, DetectedValue<string>.Detected("pnpm", 1, Ev("pnpm-lock.yaml", "lockfile")),
                    "package.json", "pnpm-lock.yaml", ["apps/*"], ["turbo"]),
            ],
            Units:
            [
                new Unit("apps/web", "web", Ecosystem.Node, "apps/web/package.json", "", UnitKind.Application,
                    ["packages/ui"], InExampleDirectory: false, ManifestReadable: true),
            ],
            Deployables:
            [
                new DeployableUnit(
                    "apps/web",
                    UnitRole.Website,
                    DetectedValue<string>.Detected("vite", 0.95, ev),
                    DetectedValue<string>.Defaulted("20", "no engines field; current LTS"),
                    new DetectedBuild(
                        DetectedValue<Builder>.Detected(Builder.Static, 0.9, ev),
                        DetectedValue<string>.Detected("", 0.9, ev),
                        DetectedValue<string>.Detected("apps/web", 0.9, ev),
                        DetectedValue<string>.Detected("pnpm install --frozen-lockfile", 0.9, ev),
                        DetectedValue<string>.UserSet("pnpm build", [ev], changedSinceChosen: true),
                        DetectedValue<string>.Detected("apps/web/dist", 0.9, ev),
                        DetectedValue<string>.NotApplicable("static build")),
                    new DetectedRun(
                        DetectedValue<string>.NotApplicable("static site"),
                        DetectedValue<int>.Inconclusive("server file could not be read"),
                        DetectedValue<string>.Defaulted("/", "static site root")),
                    0.95),
            ],
            Ambiguities: [new Ambiguity(SpecOverrideFields.OutputDirectory, "apps/web", ["apps/web/dist", "apps/web/build"], "two outputs")],
            OverridesApplied: [Override("8080", "abc")],
            IsInconclusive: true,
            InconclusiveReasons: ["tree truncated under vendor"]);

        var json = DetectionJson.SerializeResult(result);
        var back = DetectionJson.DeserializeResult(json);

        Assert.Contains("\"UserSet\"", json);
        Assert.Contains("\"Website\"", json);
        Assert.Contains("\"Static\"", json);
        Assert.Contains("\"Node\"", json);
        Assert.Contains("\"Application\"", json);
        Assert.DoesNotContain("\"status\":3", json);

        Assert.NotNull(back);
        Assert.Equal(result.CommitSha, back!.CommitSha);
        Assert.Equal(1, back.PipelineVersion);
        Assert.True(back.IsInconclusive);
        Assert.Equal(["tree truncated under vendor"], back.InconclusiveReasons);
        Assert.Equal("pnpm", back.Workspaces.Single().Manager.Value);
        Assert.Equal(["apps/*"], back.Workspaces.Single().MemberGlobs);
        Assert.Equal(["packages/ui"], back.Units.Single().DependsOn);
        Assert.Equal(UnitKind.Application, back.Units.Single().Kind);

        var web = back.Deployables.Single();
        Assert.Equal(UnitRole.Website, web.Role);
        Assert.Equal(Builder.Static, web.Build.Builder.Value);
        Assert.Equal("apps/web/dist", web.Build.OutputDirectory.Value);
        Assert.Equal(DetectionStatus.UserSet, web.Build.BuildCommand.Status);
        Assert.True(web.Build.BuildCommand.RepositoryChangedSinceChosen);
        Assert.Equal(DetectionStatus.Inconclusive, web.Run.Port.Status);
        Assert.Equal(result.Deployables[0].Framework.Fingerprint(), web.Framework.Fingerprint());
        Assert.Equal(result.Ambiguities[0].Candidates, back.Ambiguities.Single().Candidates);
        Assert.Equal(result.OverridesApplied[0], back.OverridesApplied.Single());
    }

    [Fact]
    public void DetectionResult_RoundTripsItsReleaseCommandAndDeclaredProcesses()
    {
        var ev = Ev("Procfile", "Procfile release: npx prisma migrate deploy (line 2)", "explicit-config", EvidenceTiers.ExplicitConfig);
        var worker = Ev("Procfile", "Procfile worker: node worker.js (line 3)", "explicit-config", EvidenceTiers.ExplicitConfig);
        var result = new DetectionResult(
            SnapshotFixture.DefaultSha, 2, [], [],
            [
                new DeployableUnit("", UnitRole.Server,
                    DetectedValue<string>.Detected("express", 0.9, ev),
                    DetectedValue<string>.NotApplicable("nothing pins a version"),
                    new DetectedBuild(
                        DetectedValue<Builder>.Defaulted(Builder.Nixpacks, "no Dockerfile"),
                        DetectedValue<string>.Detected("", 1, ev),
                        DetectedValue<string>.Detected("", 1, ev),
                        DetectedValue<string>.Defaulted("npm ci", "lockfile"),
                        DetectedValue<string>.NotApplicable("no build script"),
                        DetectedValue<string>.NotApplicable("a server"),
                        DetectedValue<string>.NotApplicable("no Dockerfile")),
                    new DetectedRun(
                        DetectedValue<string>.Detected("node server.js", 1, ev),
                        DetectedValue<int>.Defaulted(3000, "express default"),
                        DetectedValue<string>.NotApplicable("no health path"),
                        DetectedValue<string>.Detected("npx prisma migrate deploy", 1, ev)),
                    1,
                    "package.json"),
            ],
            [], [], false, [],
            Processes: [new DeclaredProcess("", "worker", UnitRole.Worker, "node worker.js", [worker])]);

        var json = DetectionJson.SerializeResult(result);
        var back = DetectionJson.DeserializeResult(json);

        Assert.NotNull(back);
        Assert.Contains("\"releaseCommand\"", json);
        Assert.Contains("\"Worker\"", json);
        var release = back!.Deployables.Single().Run.ReleaseCommand;
        Assert.NotNull(release);
        Assert.Equal("npx prisma migrate deploy", release!.Value);
        Assert.Equal(DetectionStatus.Detected, release.Status);
        Assert.Equal(result.Deployables[0].Run.ReleaseCommand!.Fingerprint(), release.Fingerprint());
        var process = Assert.Single(back.Processes!);
        Assert.Equal(("", "worker", UnitRole.Worker, "node worker.js"), (process.UnitPath, process.Name, process.Role, process.Command));
        Assert.Equal([worker], process.Evidence);
        Assert.Equal(json, DetectionJson.SerializeResult(back));
    }

    [Fact]
    public void DetectionResult_RoundTripsAProcessSchedule_AndItsDeclaredDatastores()
    {
        var cron = Ev("render.yaml", "render.yaml, 'nightly': schedule: 0 3 * * *", "explicit-config", EvidenceTiers.ExplicitConfig);
        var db = Ev("compose.yaml", "compose.yaml service 'db' pulls postgres:16", "explicit-config", EvidenceTiers.ExplicitConfig);
        var result = new DetectionResult(
            SnapshotFixture.DefaultSha, 14, [], [], [], [], [], false, [],
            Processes:
            [
                new DeclaredProcess("api", "nightly", UnitRole.Job, "node jobs/nightly.js", [cron],
                    DetectedValue<string>.Detected("0 3 * * *", 1, cron)),
                new DeclaredProcess("api", "worker", UnitRole.Worker, "node worker.js", [cron],
                    DetectedValue<string>.NotApplicable("a worker runs continuously")),
                new DeclaredProcess("api", "cleanup", UnitRole.Job, "node cleanup.js", [cron],
                    DetectedValue<string>.Inconclusive("render.yaml declares job cleanup with no schedule")),
            ],
            Datastores:
            [
                new DeclaredDatastore("db", DeclaredDatastoreEngines.Postgres, "16", "compose.yaml", [db]),
                new DeclaredDatastore("cache", DeclaredDatastoreEngines.Redis, null, "compose.yaml", [db]),
            ]);

        var json = DetectionJson.SerializeResult(result);
        var back = DetectionJson.DeserializeResult(json);

        Assert.NotNull(back);
        Assert.Contains("\"schedule\"", json);
        Assert.Contains("\"datastores\"", json);
        Assert.Equal(
            result.Processes!.Select(p => p.Schedule!.Fingerprint()),
            back!.Processes!.Select(p => p.Schedule!.Fingerprint()));
        Assert.Equal("0 3 * * *", back.Processes![0].Schedule!.Value);
        Assert.Equal([cron], back.Processes[0].Schedule!.Evidence);
        Assert.Equal(DetectionStatus.NotApplicable, back.Processes[1].Schedule!.Status);
        Assert.Equal(DetectionStatus.Inconclusive, back.Processes[2].Schedule!.Status);
        Assert.Equal(
            [("db", "postgres", "16", "compose.yaml"), ("cache", "redis", (string?)null, "compose.yaml")],
            back.Datastores!.Select(d => (d.Name, d.Engine, d.Version, d.SourcePath)));
        Assert.Equal([db], back.Datastores![0].Evidence);
        Assert.Equal(json, DetectionJson.SerializeResult(back));
    }

    [Fact]
    public void ADetectionResultStoredByVersion13_ReadsBackWithNoScheduleAndNoDatastores_MeaningNotLookedAt()
    {
        var worker = Ev("Procfile", "Procfile worker: node worker.js (line 2)", "explicit-config", EvidenceTiers.ExplicitConfig);
        var json = DetectionJson.SerializeResult(new DetectionResult(
            SnapshotFixture.DefaultSha, 13, [], [], [], [], [], false, [],
            Processes: [new DeclaredProcess("", "worker", UnitRole.Worker, "node worker.js", [worker])]));
        var v13 = json
            .Replace(",\"schedule\":null", "", StringComparison.Ordinal)
            .Replace(",\"datastores\":null", "", StringComparison.Ordinal);
        Assert.DoesNotContain("schedule", v13);
        Assert.DoesNotContain("datastores", v13);

        var back = DetectionJson.DeserializeResult(v13);

        Assert.NotNull(back);
        Assert.Null(Assert.Single(back!.Processes!).Schedule);
        Assert.Null(back.Datastores);
    }

    [Fact]
    public void ADatastoreWithAHoleInIt_IsACacheMiss_NotADatastoreWithNoEvidence()
    {
        var db = Ev("compose.yaml", "compose.yaml service 'db' pulls postgres:16", "explicit-config", EvidenceTiers.ExplicitConfig);
        var json = DetectionJson.SerializeResult(new DetectionResult(
            SnapshotFixture.DefaultSha, 14, [], [], [], [], [], false, [],
            Datastores: [new DeclaredDatastore("db", DeclaredDatastoreEngines.Postgres, "16", "compose.yaml", [db])]));
        var broken = json.Replace("\"engine\":\"postgres\"", "\"engine\":null", StringComparison.Ordinal);
        Assert.NotEqual(json, broken);

        Assert.Null(DetectionJson.DeserializeResult(broken));
    }

    [Fact]
    public void AnAmbiguitysAlternatives_RoundTripThroughJson_KeyedByCandidate()
    {
        var a = Ev("a/A.sln", "A.sln lists 'shared/Domain/Domain.csproj'", "dotnet", EvidenceTiers.ExplicitConfig);
        var b = Ev("b/B.sln", "B.sln lists 'shared/Domain/Domain.csproj'", "dotnet", EvidenceTiers.ExplicitConfig);
        var result = new DetectionResult(
            SnapshotFixture.DefaultSha, 5, [], [], [],
            [
                new Ambiguity(SpecOverrideFields.Solution, "", ["a/A.sln", "b/B.sln"], "both list shared/Domain",
                    new Dictionary<string, IReadOnlyList<CandidateValue>>
                    {
                        ["a/A.sln"] = [new CandidateValue("shared/Domain", CandidateValue.WorkspaceRootField, "a", a)],
                        ["b/B.sln"] =
                        [
                            new CandidateValue("shared/Domain", CandidateValue.WorkspaceRootField, "b", b),
                            new CandidateValue("shared/Domain", SpecOverrideFields.BuildContext, "b", b),
                        ],
                    }),
                new Ambiguity(SpecOverrideFields.Port, "api", ["3000", "8080"], "two ports"),
            ],
            [], false, []);

        var json = DetectionJson.SerializeResult(result);
        var back = DetectionJson.DeserializeResult(json);

        Assert.NotNull(back);
        // Candidate keys are paths and names, not properties: they keep their case and punctuation.
        Assert.Contains("\"a/A.sln\":[", json);
        var question = back!.Ambiguities[0];
        Assert.NotNull(question.Alternatives);
        Assert.Equal(["a/A.sln", "b/B.sln"], question.Alternatives!.Keys);
        Assert.Equal(result.Ambiguities[0].Alternatives!["b/B.sln"], question.Alternatives["b/B.sln"]);
        Assert.Null(back.Ambiguities[1].Alternatives);
        Assert.Equal(json, DetectionJson.SerializeResult(back));
    }

    [Fact]
    public void AnAmbiguityStoredBeforeAlternatives_ReadsBackWithNone()
    {
        var json = DetectionJson.SerializeResult(new DetectionResult(
            SnapshotFixture.DefaultSha, 4, [], [], [], [new Ambiguity(SpecOverrideFields.Solution, "", ["A.sln", "B.sln"], "overlap")],
            [], false, []));
        var v4 = json.Replace(",\"alternatives\":null", "", StringComparison.Ordinal);
        Assert.DoesNotContain("alternatives", v4);

        var back = DetectionJson.DeserializeResult(v4);

        Assert.NotNull(back);
        Assert.Null(Assert.Single(back!.Ambiguities).Alternatives);
    }

    [Fact]
    public void AResultWhoseAlternativesHoldANullValue_IsNotWhole()
    {
        var json = DetectionJson.SerializeResult(new DetectionResult(
            SnapshotFixture.DefaultSha, 5, [], [], [],
            [
                new Ambiguity(SpecOverrideFields.Solution, "", ["A.sln"], "overlap",
                    new Dictionary<string, IReadOnlyList<CandidateValue>>
                    {
                        ["A.sln"] = [new CandidateValue("lib", CandidateValue.WorkspaceRootField, "", Ev("A.sln", "lists lib"))],
                    }),
            ],
            [], false, []));
        var broken = json.Replace("\"evidence\":{", "\"evidence\":null,\"was\":{", StringComparison.Ordinal);
        Assert.NotEqual(json, broken);

        Assert.Null(DetectionJson.DeserializeResult(broken));
    }

    [Fact]
    public void ADetectionResultStoredBeforeReleaseCommandsAndProcesses_ReadsBackWithBothNull_MeaningNotLookedAt()
    {
        var json = DetectionJson.SerializeResult(new DetectionResult(
            SnapshotFixture.DefaultSha, 1, [], [], [], [], [], false, []));
        var v1 = json.Replace(",\"processes\":null", "", StringComparison.Ordinal);
        Assert.DoesNotContain("processes", v1);

        var back = DetectionJson.DeserializeResult(v1);

        Assert.NotNull(back);
        Assert.Null(back!.Processes);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{\"owner\":")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("{\"owner\":\"o\",\"repo\":\"r\",\"commitSha\":\"x\",\"tree\":null,\"files\":{},\"unreadable\":[]}")]
    public void MalformedJson_DeserializesToNull_NotAnException(string? json)
    {
        Assert.Null(DetectionJson.DeserializeSnapshot(json));
        Assert.Null(DetectionJson.DeserializeResult(json));
    }

    // ---- SnapshotFixture ------------------------------------------------------------------------

    [Fact]
    public void SnapshotFixture_BuildsWhatItWasTold()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .At("1111111111111111111111111111111111111111")
            .File("./api/Api.csproj", "<Project />")
            .Path("api/Program.cs", 300)
            .Dir("empty")
            .Submodule("ext/lib")
            .Unreadable("api/data.bin", UnreadableReason.Binary)
            .Truncated("node_modules")
            .Build();

        Assert.Equal("o", snapshot.Owner);
        Assert.Equal("r", snapshot.Repo);
        Assert.Equal("1111111111111111111111111111111111111111", snapshot.CommitSha);
        Assert.True(snapshot.Truncated);
        Assert.Equal(["api/Api.csproj"], snapshot.Files.Keys);
        Assert.Equal(11, snapshot.Files["api/Api.csproj"].Size);
        Assert.Equal(PathEntryKind.File, snapshot.Tree.KindOf("api/Api.csproj"));
        Assert.Equal(300, snapshot.Tree.Entries.Single(e => e.Path == "api/Program.cs").Size);
        Assert.Equal(PathEntryKind.Directory, snapshot.Tree.KindOf("empty"));
        Assert.Equal(PathEntryKind.Submodule, snapshot.Tree.KindOf("ext/lib"));
        Assert.Equal(
            [
                new UnreadablePath("ext/lib", UnreadableReason.Submodule),
                new UnreadablePath("api/data.bin", UnreadableReason.Binary),
                new UnreadablePath("node_modules", UnreadableReason.TreeTruncated),
            ],
            snapshot.Unreadable);
        Assert.False(snapshot.Tree.Contains("api/data.bin"));
    }
}
