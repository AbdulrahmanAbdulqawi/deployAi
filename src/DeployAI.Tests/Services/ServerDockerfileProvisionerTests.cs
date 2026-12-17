using System.Runtime.CompilerServices;
using DeployAI.Api.Services;
using DeployAI.Core.Deployments.Generation;
using DeployAI.Core.Detection;
using DeployAI.Infrastructure.Adapters;
using DeployAI.Infrastructure.Detection;
using DeployAI.Tests.Detection;
using DeployAI.Tests.Adapters;
using DeployAI.Infrastructure.GitHub;
using static DeployAI.Tests.Detection.DotnetWorkspaceMapperTests;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace DeployAI.Tests.Services;

public class ServerDockerfileProvisionerTests
{
    private const string Owner = "tester";
    private const string Repo = "yemenConnect";
    private const string Branch = "main";




    [Fact]
    public async Task EnsureDockerfileForUnitAsync_WritesNothingWhenTheFileIsAlreadyWhatItWouldGenerate()
    {
        // Four consecutive deploys of one app appended four commits to the user's own history that
        // changed nothing, all sharing one message. Generation is deterministic, so a redeploy of an
        // unchanged app must produce no commit at all -- a repository DeployAI writes into belongs
        // to someone, and its history is a product surface.
        var github = SingleProject();
        var generated = await GenerateOnceAsync(github);

        // Second run: the file is now exactly what the generator produces.
        var second = new Mock<IGitHubService>();
        StubDirectory(second, "api", File("api/My.Api.csproj"));
        StubFile(second, "api/My.Api.csproj", WebCsproj);
        second.Setup(g => g.GetFileMetadataAsync(
                It.IsAny<string>(), Owner, Repo, "api/Dockerfile", Branch, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubFileMetadata(generated, "sha-1"));

        var result = await EnsureApiAsync(second);

        // Still reports where the build context is -- doing nothing is not the same as failing.
        Assert.NotNull(result);
        Assert.Equal("api", result.BaseDirectory);
        Assert.Equal(DockerfileProvisionOutcome.Unchanged, result.Outcome);
        Assert.Null(result.CommitSha);

        second.Verify(g => g.UpsertFileAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_CommitsWhenTheGeneratedContentHasChanged()
    {
        // The other half: a real change must still reach the repository, and must not claim to be
        // adding a file that is already there.
        var github = SingleProject();
        github.Setup(g => g.GetFileMetadataAsync(
                It.IsAny<string>(), Owner, Repo, "api/Dockerfile", Branch, It.IsAny<CancellationToken>()))
            // An older generation of DeployAt's own file. A file without the marker is somebody
            // else's and is never rewritten -- see the user-owned tests below.
            .ReturnsAsync(new GitHubFileMetadata(GeneratedDockerfile.Marker + "\nFROM scratch\n# an older generation\n", "sha-1"));

        string? message = null;
        github.Setup(g => g.UpsertFileAsync(
                It.IsAny<string>(), Owner, Repo, It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), Branch, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback((string _, string _, string _, string _, string _,
                       string commitMessage, string _, string? _, CancellationToken _) => message = commitMessage)
            .ReturnsAsync("sha-2");

        await EnsureApiAsync(github);

        Assert.NotNull(message);
        Assert.StartsWith("Update Dockerfile", message);
    }

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_ComparesAgainstDecodedContent()
    {
        // The reason the guard never fired: GetFileMetadataAsync already decodes, and the comparison
        // decoded it a second time, threw FormatException on plain text, swallowed it, and answered
        // "different". A caught exception returning the unsafe answer is invisible.
        var github = SingleProject();
        var generated = await GenerateOnceAsync(github);

        Assert.DoesNotContain("RnJvbSA", generated, StringComparison.Ordinal);
        Assert.Contains("FROM ", generated, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EnsureSsrWebsiteDockerfileAsync_WritesNothingWhenTheFileIsUnchanged()
    {
        var first = new Mock<IGitHubService>();
        StubDirectory(first, "apps/web", File("apps/web/package.json"));
        StubFile(first, "apps/web/package.json",
            """{ "name": "web", "dependencies": { "next": "15.0.0" }, "scripts": { "build": "next build" } }""");
        var written = CaptureUpsert(first, out _);

        await Create(first).EnsureSsrWebsiteDockerfileAsync(
            "token", Owner, Repo, Branch, "apps/web", "next", [], null, null, null, "dist", CancellationToken.None);
        Assert.NotNull(written.Value);

        var second = new Mock<IGitHubService>();
        StubDirectory(second, "apps/web", File("apps/web/package.json"));
        StubFile(second, "apps/web/package.json",
            """{ "name": "web", "dependencies": { "next": "15.0.0" }, "scripts": { "build": "next build" } }""");
        second.Setup(g => g.GetFileMetadataAsync(
                It.IsAny<string>(), Owner, Repo, "apps/web/Dockerfile", Branch, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubFileMetadata(written.Value!, "sha-1"));

        var result = await Create(second).EnsureSsrWebsiteDockerfileAsync(
            "token", Owner, Repo, Branch, "apps/web", "next", [], null, null, null, "dist", CancellationToken.None);

        Assert.NotNull(result);
        second.Verify(g => g.UpsertFileAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }




    [Fact]
    public async Task EnsureSsrWebsiteDockerfileAsync_AUsersOwnDockerfilesPortIsReadAtTheReadRef()
    {
        var github = new Mock<IGitHubService>();
        github.Setup(g => g.ListAllContentsAsync(
                It.IsAny<string>(), Owner, Repo, "apps/web", "abc123", It.IsAny<CancellationToken>()))
            .ReturnsAsync([File("apps/web/package.json")]);
        StubFileAt(github, "apps/web/package.json", "abc123",
            """{ "name": "web", "dependencies": { "next": "15.0.0" }, "scripts": { "build": "next build" } }""");
        github.Setup(g => g.GetFileMetadataAsync(
                It.IsAny<string>(), Owner, Repo, "apps/web/Dockerfile", Branch, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubFileMetadata(UserNextDockerfile, "sha-head"));
        github.Setup(g => g.GetFileMetadataAsync(
                It.IsAny<string>(), Owner, Repo, "apps/web/Dockerfile", "abc123", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubFileMetadata(UserNextDockerfile.Replace("EXPOSE 4000", "EXPOSE 4100"), "sha-pinned"));

        var result = await Create(github).EnsureSsrWebsiteDockerfileAsync(
            "token", Owner, Repo, Branch, "apps/web", "next", [], null, null, null, "dist", CancellationToken.None,
            readRef: "abc123");

        Assert.NotNull(result);
        Assert.Equal(DockerfileProvisionOutcome.UserOwned, result.Outcome);
        Assert.Equal(4100, result.DeclaredPort);
    }


    [Fact]
    public async Task EnsureDockerfileForUnitAsync_DeployAtsOwnDockerfileDeclaresNoUserPort()
    {
        var github = SingleProject();
        CaptureUpsert(github, out _);

        var result = await EnsureApiAsync(github);

        Assert.NotNull(result);
        Assert.Equal(DockerfileProvisionOutcome.Created, result.Outcome);
        Assert.Null(result.DeclaredPort);
    }


    [Fact]
    public async Task EnsureSsrWebsiteDockerfileAsync_ReadsTheAppAtTheReadRef_AndWritesToTheBranch()
    {
        // DD-1. The deploy builds the commit it was pinned to; branch HEAD can be ahead of it. The
        // package.json and lockfile the Dockerfile is generated from are read there -- but the
        // Dockerfile is committed to the branch, so whose file it is, and the write, stay on it.
        var github = new Mock<IGitHubService>();
        github.Setup(g => g.ListAllContentsAsync(
                It.IsAny<string>(), Owner, Repo, "apps/web", "abc123", It.IsAny<CancellationToken>()))
            .ReturnsAsync([File("apps/web/package.json"), File("apps/web/package-lock.json")]);
        StubFileAt(github, "apps/web/package.json", "abc123",
            """{ "name": "web", "dependencies": { "next": "15.0.0" }, "scripts": { "build": "next build" } }""");
        StubFileAt(github, "apps/web/package-lock.json", "abc123", "{}");
        var written = CaptureUpsert(github, out var path);

        var result = await Create(github).EnsureSsrWebsiteDockerfileAsync(
            "token", Owner, Repo, Branch, "apps/web", "next", [], null, null, null, "dist", CancellationToken.None,
            readRef: "abc123");

        Assert.NotNull(result);
        Assert.Equal(DockerfileProvisionOutcome.Created, result.Outcome);
        Assert.Equal("apps/web/Dockerfile", path.Value);
        Assert.NotNull(written.Value);
        github.Verify(g => g.GetFileContentAsync(
            It.IsAny<string>(), Owner, Repo, "apps/web/package.json", "abc123", It.IsAny<CancellationToken>()), Times.Once);
        github.Verify(g => g.GetFileContentAsync(
            It.IsAny<string>(), Owner, Repo, "apps/web/package-lock.json", "abc123", It.IsAny<CancellationToken>()), Times.Once);
        github.Verify(g => g.GetFileContentAsync(
            It.IsAny<string>(), Owner, Repo, It.IsAny<string>(), Branch, It.IsAny<CancellationToken>()), Times.Never);
        github.Verify(g => g.GetFileMetadataAsync(
            It.IsAny<string>(), Owner, Repo, "apps/web/Dockerfile", Branch, It.IsAny<CancellationToken>()), Times.Once);
        github.Verify(g => g.UpsertFileAsync(
            It.IsAny<string>(), Owner, Repo, "apps/web/Dockerfile", It.IsAny<string>(),
            It.IsAny<string>(), Branch, It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task EnsureSsrWebsiteDockerfileAsync_WithADetectedManager_DoesNotProbeForAnNpmLockfile()
    {
        // DD-2: detection already read the tree at this commit and named the manager and its lockfile.
        // Asking GitHub for package-lock.json again is a second answer to the same question -- and for
        // a pnpm app the wrong question.
        var github = NextApp();
        var written = CaptureUpsert(github, out _);

        var result = await Create(github).EnsureSsrWebsiteDockerfileAsync(
            "token", Owner, Repo, Branch, "apps/web", "next", [], null, null, null, "dist", CancellationToken.None,
            packageManager: PackageManagerNames.Pnpm, lockfileName: "pnpm-lock.yaml");

        Assert.NotNull(result);
        github.Verify(g => g.GetFileContentAsync(
            It.IsAny<string>(), Owner, Repo, It.Is<string>(p => p.EndsWith("package-lock.json")),
            It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Contains("COPY package.json pnpm-lock.yaml* pnpm-workspace.yaml* .npmrc* ./", written.Value);
        Assert.Contains("RUN pnpm install --frozen-lockfile", written.Value);
    }

    [Fact]
    public async Task EnsureSsrWebsiteDockerfileAsync_WithNoManager_StillProbesForTheNpmLockfile()
    {
        // The npm default path: a caller with no detection answer gets exactly what it got before.
        var github = NextApp();
        StubFile(github, "apps/web/package-lock.json", "{}");
        var written = CaptureUpsert(github, out _);

        await Create(github).EnsureSsrWebsiteDockerfileAsync(
            "token", Owner, Repo, Branch, "apps/web", "next", [], null, null, null, "dist", CancellationToken.None);

        github.Verify(g => g.GetFileContentAsync(
            It.IsAny<string>(), Owner, Repo, "apps/web/package-lock.json", Branch, It.IsAny<CancellationToken>()), Times.Once);
        Assert.Contains("COPY package.json package-lock.json* ./", written.Value);
        Assert.Contains("RUN npm ci || npm install", written.Value);
    }

    [Fact]
    public async Task EnsureSsrWebsiteDockerfileAsync_ADetectedNpmLockfile_WritesWhatTheProbeWould()
    {
        // Idempotence across the switch from probing to detection: an npm app whose Dockerfile was
        // generated from the probe must not get a new commit now that detection names its lockfile.
        var probed = NextApp();
        StubFile(probed, "apps/web/package-lock.json", "{}");
        var fromProbe = CaptureUpsert(probed, out _);
        await Create(probed).EnsureSsrWebsiteDockerfileAsync(
            "token", Owner, Repo, Branch, "apps/web", "next", [], null, null, null, "dist", CancellationToken.None);

        var detected = NextApp();
        var fromDetection = CaptureUpsert(detected, out _);
        await Create(detected).EnsureSsrWebsiteDockerfileAsync(
            "token", Owner, Repo, Branch, "apps/web", "next", [], null, null, null, "dist", CancellationToken.None,
            packageManager: PackageManagerNames.Npm, lockfileName: "package-lock.json");

        Assert.NotNull(fromProbe.Value);
        Assert.Equal(fromProbe.Value, fromDetection.Value);
        detected.Verify(g => g.GetFileContentAsync(
            It.IsAny<string>(), Owner, Repo, "apps/web/package-lock.json", It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task EnsureSsrWebsiteDockerfileAsync_AUsersOwnDockerfileDeclaresThePortItExposes()
    {
        var github = NextApp();
        github.Setup(g => g.GetFileMetadataAsync(
                It.IsAny<string>(), Owner, Repo, "apps/web/Dockerfile", Branch, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubFileMetadata(UserNextDockerfile, "sha-user"));

        var result = await Create(github).EnsureSsrWebsiteDockerfileAsync(
            "token", Owner, Repo, Branch, "apps/web", "next", [], null, null, null, "dist", CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(4000, result.DeclaredPort);
    }

    // Internhub (2026-12-11): a compose app's server Dockerfile predated the migration step and was never
    // regenerated, so its new database stayed empty. A compose build is the branch as it is, so DeployAt's
    // update is offered as one pull request rather than committed to the deployed branch.

    private static Task<ServerDockerfileResult?> ProposeApiAsync(Mock<IGitHubService> github)
    {
        var (unit, snapshot) = Detected(SnapshotFixture.Repo($"{Owner}/{Repo}")
            .At(PinnedSha)
            .File("api/My.Api.csproj", WebCsproj)
            .Build(), "api");
        return Create(github).ProposeDockerfileForUnitAsync("token", Owner, Repo, Branch, unit, snapshot, CancellationToken.None);
    }

    private static void StaleGeneratedDockerfile(Mock<IGitHubService> github) =>
        github.Setup(g => g.GetFileMetadataAsync(
                It.IsAny<string>(), Owner, Repo, "api/Dockerfile", Branch, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubFileMetadata(GeneratedDockerfile.Marker + "\nFROM scratch\n", "sha-1"));

    [Fact]
    public async Task ProposeDockerfileForUnitAsync_OffersAStaleGeneratedFileAsOnePullRequest_AndNeverCommitsToTheBranch()
    {
        var github = SingleProject();
        StaleGeneratedDockerfile(github);
        github.Setup(g => g.GetBranchHeadShaAsync(It.IsAny<string>(), Owner, Repo, Branch, It.IsAny<CancellationToken>()))
            .ReturnsAsync("base-sha");
        string? headBranch = null;
        IReadOnlyList<(string Path, string Content)>? committed = null;
        github.Setup(g => g.CommitChangesAsync(It.IsAny<string>(), Owner, Repo, It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyList<(string Path, string Content)>>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback((string _, string _, string _, string branch, string _, IReadOnlyList<(string Path, string Content)> files, IReadOnlyList<string> _, CancellationToken _) =>
                (headBranch, committed) = (branch, files))
            .ReturnsAsync("pr-commit");
        github.Setup(g => g.CreatePullRequestAsync(It.IsAny<string>(), Owner, Repo, It.IsAny<string>(), It.IsAny<string>(), Branch,
                It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubPullRequestResponse(7, "https://github.com/tester/yemenConnect/pull/7"));

        var result = await ProposeApiAsync(github);

        Assert.NotNull(result);
        Assert.Equal(DockerfileProvisionOutcome.Proposed, result.Outcome);
        Assert.Equal(7, result.PullRequestNumber);
        Assert.Null(result.CommitSha);
        Assert.StartsWith("deployat/dockerfile-", headBranch);
        var file = Assert.Single(committed!);
        Assert.Equal("api/Dockerfile", file.Path);
        Assert.Contains("dotnet publish My.Api.csproj", file.Content);
        github.Verify(g => g.UpsertFileAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
        github.Verify(g => g.CommitChangesAsync(It.IsAny<string>(), Owner, Repo, Branch, It.IsAny<string>(),
            It.IsAny<IReadOnlyList<(string Path, string Content)>>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ProposeDockerfileForUnitAsync_AnOpenPullRequestAlreadyCarryingTheFile_WritesNothing()
    {
        var github = SingleProject();
        StaleGeneratedDockerfile(github);
        var desired = await GenerateOnceAsync(SingleProject());
        github.Setup(g => g.FindOpenPullRequestAsync(It.IsAny<string>(), Owner, Repo, Branch, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string _, string _, string _, string _, string head, CancellationToken _) =>
                Task.FromResult<GitHubOpenPullRequest?>(new GitHubOpenPullRequest(7, "https://example/pull/7", new GitHubPullRequestRef(head))));
        github.Setup(g => g.GetFileMetadataAsync(It.IsAny<string>(), Owner, Repo, "api/Dockerfile",
                It.Is<string>(r => r.StartsWith("deployat/dockerfile-")), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubFileMetadata(desired, "sha-head"));

        var result = await ProposeApiAsync(github);

        Assert.Equal(DockerfileProvisionOutcome.Proposed, result!.Outcome);
        Assert.Equal(7, result.PullRequestNumber);
        github.Verify(g => g.CommitChangesAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<IReadOnlyList<(string Path, string Content)>>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()), Times.Never);
        github.Verify(g => g.CreatePullRequestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ProposeDockerfileForUnitAsync_CreatesNoDockerfileWhereDeployAtHasNone()
    {
        // A compose app builds what its compose file names; a new file at DeployAt's chosen path might be
        // built by nothing.
        var github = SingleProject();

        var result = await ProposeApiAsync(github);

        Assert.Equal(DockerfileProvisionOutcome.Unchanged, result!.Outcome);
        Assert.NotNull(result.Notice);
        github.Verify(g => g.CreatePullRequestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        github.Verify(g => g.UpsertFileAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_RegeneratesAFileThatCarriesTheMarker()
    {
        var github = SingleProject();
        github.Setup(g => g.GetFileMetadataAsync(
                It.IsAny<string>(), Owner, Repo, "api/Dockerfile", Branch, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubFileMetadata(GeneratedDockerfile.Marker + "\nFROM scratch\n", "sha-1"));
        var written = CaptureUpsert(github, out _, out var message, out var sha);

        var result = await EnsureApiAsync(github);

        Assert.NotNull(result);
        Assert.Equal(DockerfileProvisionOutcome.Updated, result.Outcome);
        Assert.Null(result.Notice);
        Assert.StartsWith(GeneratedDockerfile.Marker + "\n", written.Value);
        Assert.Contains("dotnet publish My.Api.csproj", written.Value);
        Assert.StartsWith("Update Dockerfile", message.Value);
        Assert.Equal("sha-1", sha.Value);
    }

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_CreatesAMarkedFileWhenThereIsNone()
    {
        var github = SingleProject();
        var written = CaptureUpsert(github, out var path, out var message, out _);

        var result = await EnsureApiAsync(github);

        Assert.NotNull(result);
        Assert.Equal(DockerfileProvisionOutcome.Created, result.Outcome);
        Assert.Equal("api/Dockerfile", path.Value);
        Assert.StartsWith(GeneratedDockerfile.Marker + "\n", written.Value);
        Assert.StartsWith("Add Dockerfile", message.Value);
    }

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_ReturnsTheCommitThatWroteTheFile()
    {
        // A Coolify deploy is pinned to one commit. The Dockerfile is written after that commit was
        // chosen, so the deploy has to learn which commit holds it, or it builds the one before.
        var github = SingleProject();
        CaptureUpsert(github, out _);

        var result = await EnsureApiAsync(github);

        Assert.NotNull(result);
        Assert.Equal("sha", result.CommitSha);
    }

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_RegeneratesAndMarksTheOldGeneratorsUnmarkedOutput()
    {
        // Every app deployed before the marker existed has DeployAt's Dockerfile without it. Treating
        // those as the user's would freeze them at whatever the generator wrote that day -- the
        // created-once failure this regeneration was added to end.
        var github = SingleProject();
        github.Setup(g => g.GetFileMetadataAsync(
                It.IsAny<string>(), Owner, Repo, "api/Dockerfile", Branch, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubFileMetadata(GeneratedDockerfileTests.LegacyDotnetDockerfile, "sha-1"));
        var written = CaptureUpsert(github, out _, out var message, out _);

        var result = await EnsureApiAsync(github);

        Assert.NotNull(result);
        Assert.Equal(DockerfileProvisionOutcome.Updated, result.Outcome);
        Assert.StartsWith(GeneratedDockerfile.Marker + "\n", written.Value);
        // The commit names what changed: this one also hands the file a marker it never had.
        Assert.Contains("mark", message.Value, StringComparison.OrdinalIgnoreCase);
    }

    // ---- Plan item 2.10: a workspace member's image is built from the workspace root. ----

    private const string TurboRootPackageJson =
        """{ "name": "mono", "private": true, "packageManager": "pnpm@9.12.0", "devDependencies": { "turbo": "2.3.0" } }""";

    private const string NextMemberPackageJson =
        """{ "name": "web", "scripts": { "build": "next build", "start": "next start" }, "dependencies": { "next": "15.0.0" } }""";

    private static Mock<IGitHubService> TurboWorkspace()
    {
        var github = new Mock<IGitHubService>();
        StubFile(github, "apps/web/package.json", NextMemberPackageJson);
        StubFile(github, "package.json", TurboRootPackageJson);
        return github;
    }

    private static Task<ServerDockerfileResult?> EnsureTurboMemberAsync(Mock<IGitHubService> github) =>
        Create(github).EnsureSsrWebsiteDockerfileAsync(
            "token", Owner, Repo, Branch, "apps/web", "next", ["NEXT_PUBLIC_API_URL"],
            "pnpm exec turbo run build --filter=web", "pnpm run start", null, ".next", CancellationToken.None,
            packageManager: PackageManagerNames.Pnpm, lockfileName: "pnpm-lock.yaml", workspaceRootDirectory: "");

    [Fact]
    public async Task EnsureSsrWebsiteDockerfileAsync_AWorkspaceMember_IsBuiltFromTheRootWithItsDockerfileBesideTheApp()
    {
        // The Dockerfile stays where every existing member app already has it -- apps/web/Dockerfile --
        // so nothing moves; only the context Coolify builds it in widens to the workspace root.
        var github = TurboWorkspace();
        var written = CaptureUpsert(github, out var path);

        var result = await EnsureTurboMemberAsync(github);

        Assert.NotNull(result);
        Assert.Equal("apps/web/Dockerfile", path.Value);
        Assert.Equal("", result.BaseDirectory);
        Assert.Equal("/apps/web/Dockerfile", result.DockerfileLocation);
        Assert.Equal(3000, result.ExposedPort);
        Assert.Equal("/", result.HealthCheckPath);
        Assert.Contains("RUN pnpm install --frozen-lockfile", written.Value);
        Assert.Contains("RUN pnpm exec turbo run build --filter=web", written.Value);
        Assert.Contains("WORKDIR /app/apps/web", written.Value);
    }

    [Fact]
    public async Task EnsureSsrWebsiteDockerfileAsync_AWorkspaceMember_KeepsAUsersOwnDockerfile()
    {
        // A Dockerfile the user wrote at apps/web was written for apps/web as its context; it is
        // neither rewritten nor handed a different context to build in.
        var github = TurboWorkspace();
        github.Setup(g => g.GetFileMetadataAsync(
                It.IsAny<string>(), Owner, Repo, "apps/web/Dockerfile", Branch, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubFileMetadata(UserNextDockerfile, "sha-user"));
        CaptureUpsert(github, out _);

        var result = await EnsureTurboMemberAsync(github);

        github.Verify(g => g.UpsertFileAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Never);
        Assert.NotNull(result);
        Assert.Equal(DockerfileProvisionOutcome.UserOwned, result.Outcome);
        Assert.Equal("apps/web", result.BaseDirectory);
        Assert.Equal("/Dockerfile", result.DockerfileLocation);
        Assert.Contains("Using your Dockerfile at apps/web/Dockerfile; DeployAt did not change it", result.Notice);
    }

    [Fact]
    public async Task EnsureSsrWebsiteDockerfileAsync_AWorkspaceMember_CommitsNothingWhenUnchanged()
    {
        var first = TurboWorkspace();
        var written = CaptureUpsert(first, out _);
        await EnsureTurboMemberAsync(first);
        Assert.NotNull(written.Value);

        var second = TurboWorkspace();
        second.Setup(g => g.GetFileMetadataAsync(
                It.IsAny<string>(), Owner, Repo, "apps/web/Dockerfile", Branch, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubFileMetadata(written.Value!, "sha-1"));

        var result = await EnsureTurboMemberAsync(second);

        Assert.NotNull(result);
        Assert.Equal(DockerfileProvisionOutcome.Unchanged, result.Outcome);
        Assert.Equal("/apps/web/Dockerfile", result.DockerfileLocation);
        second.Verify(g => g.UpsertFileAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task EnsureSsrWebsiteDockerfileAsync_AnExistingMemberApp_GetsOneUpdateCommitNamingTheChange()
    {
        // The app-directory image this replaces is DeployAt's own file at the same path, so an existing
        // member app gets exactly one "Update Dockerfile" commit whose body lists what changed.
        var github = TurboWorkspace();
        var appDirectoryImage = SsrFrontendDockerfile.Build(NextMemberPackageJson, buildTimeEnvKeys: ["NEXT_PUBLIC_API_URL"]);
        github.Setup(g => g.GetFileMetadataAsync(
                It.IsAny<string>(), Owner, Repo, "apps/web/Dockerfile", Branch, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubFileMetadata(appDirectoryImage, "sha-1"));
        CaptureUpsert(github, out _, out var message, out _);

        var result = await EnsureTurboMemberAsync(github);

        Assert.NotNull(result);
        Assert.Equal(DockerfileProvisionOutcome.Updated, result.Outcome);
        Assert.StartsWith("Update Dockerfile for the website build (generated by DeployAt)", message.Value);
        Assert.Contains("+ RUN pnpm exec turbo run build --filter=web", message.Value);
    }

    [Fact]
    public async Task EnsureSsrWebsiteDockerfileAsync_KeepsAUsersOwnDockerfileAndBuildsFromIt()
    {
        var github = NextApp();
        github.Setup(g => g.GetFileMetadataAsync(
                It.IsAny<string>(), Owner, Repo, "apps/web/Dockerfile", Branch, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubFileMetadata(UserNextDockerfile, "sha-user"));
        CaptureUpsert(github, out _);

        var result = await Create(github).EnsureSsrWebsiteDockerfileAsync(
            "token", Owner, Repo, Branch, "apps/web", "next", ["NEXT_PUBLIC_API_URL"], null, null, null, "dist", CancellationToken.None);

        github.Verify(g => g.UpsertFileAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Never);

        Assert.NotNull(result);
        Assert.Equal(DockerfileProvisionOutcome.UserOwned, result.Outcome);
        Assert.Equal("apps/web", result.BaseDirectory);
        Assert.Equal("/Dockerfile", result.DockerfileLocation);
        Assert.Equal(4000, result.ExposedPort);
        Assert.Contains("Using your Dockerfile at apps/web/Dockerfile; DeployAt did not change it", result.Notice);
    }

    [Fact]
    public async Task EnsureSsrWebsiteDockerfileAsync_RegeneratesAFileThatCarriesTheMarker()
    {
        var github = NextApp();
        github.Setup(g => g.GetFileMetadataAsync(
                It.IsAny<string>(), Owner, Repo, "apps/web/Dockerfile", Branch, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubFileMetadata(GeneratedDockerfile.Marker + "\nFROM scratch\n", "sha-1"));
        var written = CaptureUpsert(github, out _, out var message, out var sha);

        var result = await Create(github).EnsureSsrWebsiteDockerfileAsync(
            "token", Owner, Repo, Branch, "apps/web", "next", [], null, null, null, "dist", CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(DockerfileProvisionOutcome.Updated, result.Outcome);
        Assert.StartsWith(GeneratedDockerfile.Marker + "\n", written.Value);
        Assert.StartsWith("Update Dockerfile", message.Value);
        Assert.Equal("sha-1", sha.Value);
    }

    [Fact]
    public async Task EnsureSsrWebsiteDockerfileAsync_CreatesAMarkedFileWhenThereIsNone()
    {
        var github = NextApp();
        var written = CaptureUpsert(github, out var path, out var message, out _);

        var result = await Create(github).EnsureSsrWebsiteDockerfileAsync(
            "token", Owner, Repo, Branch, "apps/web", "next", [], null, null, null, "dist", CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(DockerfileProvisionOutcome.Created, result.Outcome);
        Assert.Equal("apps/web/Dockerfile", path.Value);
        Assert.StartsWith(GeneratedDockerfile.Marker + "\n", written.Value);
        Assert.StartsWith("Add Dockerfile", message.Value);
    }

    [Fact]
    public async Task EnsureSsrWebsiteDockerfileAsync_RegeneratesAndMarksTheOldGeneratorsUnmarkedOutput()
    {
        var github = NextApp();
        github.Setup(g => g.GetFileMetadataAsync(
                It.IsAny<string>(), Owner, Repo, "apps/web/Dockerfile", Branch, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubFileMetadata(GeneratedDockerfileTests.LegacySsrDockerfile, "sha-1"));
        var written = CaptureUpsert(github, out _, out var message, out _);

        var result = await Create(github).EnsureSsrWebsiteDockerfileAsync(
            "token", Owner, Repo, Branch, "apps/web", "next", [], null, null, null, "dist", CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(DockerfileProvisionOutcome.Updated, result.Outcome);
        Assert.StartsWith(GeneratedDockerfile.Marker + "\n", written.Value);
        Assert.Contains("mark", message.Value, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_TheUpdateCommitNamesTheInstructionsThatChanged()
    {
        // A generator change reaches every existing app as one commit in its history. "Update
        // Dockerfile (generated by DeployAt)" alone tells the person reading it nothing about what
        // their build now does differently -- adding curl for the health check was the first case.
        var current = await GenerateOnceAsync(SingleProject());
        var previous = current.Replace("libgssapi-krb5-2 curl", "libgssapi-krb5-2", StringComparison.Ordinal);
        Assert.NotEqual(current, previous);

        var github = SingleProject();
        github.Setup(g => g.GetFileMetadataAsync(
                It.IsAny<string>(), Owner, Repo, "api/Dockerfile", Branch, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubFileMetadata(previous, "sha-1"));
        CaptureUpsert(github, out _, out var message, out _);

        await EnsureApiAsync(github);

        Assert.StartsWith("Update Dockerfile for Coolify deployment (generated by DeployAt)", message.Value);
        Assert.Contains("+ && apt-get install -y --no-install-recommends libgssapi-krb5-2 curl \\", message.Value);
        Assert.Contains("- && apt-get install -y --no-install-recommends libgssapi-krb5-2 \\", message.Value);
        // Comments are explanation, not instructions; they are not listed as changes.
        Assert.DoesNotContain("+ # curl is for", message.Value);
    }

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_TheReleaseMarkerReachesAnExistingAppAsOneNamedCommit()
    {
        // Plan item 2.1 changed the .NET ENTRYPOINT to print the migration-failed marker. Every
        // existing .NET app gets that as one regenerated-Dockerfile commit on its next deploy, and
        // the commit has to say it was the ENTRYPOINT -- through the existing message rules.
        var current = await GenerateOnceAsync(SingleProject());
        const string oldEntrypoint =
            "ENTRYPOINT [\"/bin/sh\", \"-c\", \"if [ -x ./deployai-migrate ]; then ./deployai-migrate || exit 1; fi; exec dotnet Api.dll\"]";
        var newEntrypoint = current.Replace("\r\n", "\n").Split('\n').Single(line => line.StartsWith("ENTRYPOINT ", StringComparison.Ordinal));
        var previous = current.Replace(newEntrypoint, oldEntrypoint, StringComparison.Ordinal);
        Assert.NotEqual(current, previous);

        var github = SingleProject();
        github.Setup(g => g.GetFileMetadataAsync(
                It.IsAny<string>(), Owner, Repo, "api/Dockerfile", Branch, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubFileMetadata(previous, "sha-1"));
        CaptureUpsert(github, out _, out var message, out _);

        await EnsureApiAsync(github);

        Assert.StartsWith("Update Dockerfile for Coolify deployment (generated by DeployAt)", message.Value);
        Assert.Contains("- " + oldEntrypoint, message.Value);
        Assert.Contains("+ " + newEntrypoint, message.Value);
        Assert.Contains(DeployAI.Core.Deployments.Generation.ReleaseLogMarkers.MigrationFailed, message.Value);
    }

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_AnAppGeneratedBeforeTheMigrationLock_GetsItAsOneNamedCommit()
    {
        // D-J (plan item 4.31). The lock is worth nothing if it lands only on apps created after it: an
        // app whose repository already holds the unlocked file must have it replaced on its next
        // deploy, as one commit that names the ENTRYPOINT it changed.
        var previous = DotnetServerDockerfileTests.DockerfileBeforeTheMigrationLock()
            .Replace("\r\n", "\n")
            .Replace("My.Api/My.Api.csproj", "My.Api.csproj", StringComparison.Ordinal);
        var oldEntrypoint = previous.Split('\n').Single(line => line.StartsWith("ENTRYPOINT ", StringComparison.Ordinal));

        var github = SingleProject();
        github.Setup(g => g.GetFileMetadataAsync(
                It.IsAny<string>(), Owner, Repo, "api/Dockerfile", Branch, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubFileMetadata(previous, "sha-1"));
        var written = CaptureUpsert(github, out _, out var message, out _);

        var result = await EnsureApiAsync(github);

        Assert.True(written.Value is not null, "the unlocked Dockerfile already in the repository was left as it is");
        Assert.Equal(DockerfileProvisionOutcome.Updated, result!.Outcome);
        Assert.Contains("pg_advisory_lock(", written.Value);
        Assert.Contains("pg_advisory_unlock(", written.Value);
        Assert.DoesNotContain(oldEntrypoint, written.Value);
        Assert.StartsWith("Update Dockerfile for Coolify deployment (generated by DeployAt)", message.Value);
        Assert.Contains("- " + oldEntrypoint, message.Value);
        Assert.Contains("deployai-migrate-lock", message.Value);
    }

    // Doc 14 DD-9: a release is health-gated only on a path DeployAt knows exists, in an image it
    // knows can run the check. For a .NET server that path is the endpoint DeployAt's setup PR adds,
    // and only when the repository actually has it -- a guessed path fails every deploy forever.

    private const string GeneratedHealthController = """
        using Microsoft.AspNetCore.Mvc;

        namespace My.Api;

        [ApiController]
        [Route("api/v1/health")]
        public sealed class HealthController : ControllerBase
        {
            [HttpGet]
            public IActionResult Get() => Ok(new { status = "healthy" });
        }
        """;

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_ReportsTheGeneratedHealthEndpoint_WhenTheRepositoryHasIt()
    {
        // Read at the commit that wrote the Dockerfile ("sha" here): the deploy is pinned to it, so
        // it is the source the image is built from.
        var github = SingleProject();
        StubFileAt(github, "api/Controllers/HealthController.cs", "sha", GeneratedHealthController);
        CaptureUpsert(github, out _);

        var result = await EnsureApiAsync(github, "trigger-sha");

        Assert.NotNull(result);
        Assert.Equal("/api/v1/health", result.HealthCheckPath);
        Assert.Equal(HealthEndpointStatus.Found, result.HealthEndpoint);
    }

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_FindsTheHealthEndpointBesideTheEntryProjectOfAModularMonolith()
    {
        // The setup PR writes Controllers/ beside the web project, which in a modular monolith is
        // one level below the build root the target is configured at.
        var github = new Mock<IGitHubService>();
        StubFileAt(github, "backend/Shop.Api/Controllers/HealthController.cs", "sha", GeneratedHealthController);
        CaptureUpsert(github, out _);

        var (unit, snapshot) = Detected(ModularMonolith(), "backend/Shop.Api");
        var result = await Create(github).EnsureDockerfileForUnitAsync(
            "token", Owner, Repo, Branch, unit, snapshot, CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("/api/v1/health", result.HealthCheckPath);
    }

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_KnowsNoHealthPath_WhenTheRepositoryHasNoHealthEndpoint()
    {
        var github = SingleProject();
        CaptureUpsert(github, out _);

        var result = await EnsureApiAsync(github);

        Assert.NotNull(result);
        Assert.Null(result.HealthCheckPath);
        Assert.Equal(HealthEndpointStatus.Absent, result.HealthEndpoint);
    }

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_KnowsNoHealthPath_WhenTheHealthControllerRequiresSignIn()
    {
        // Coolify passes 2xx and 3xx only. A 401 from the check is a deploy that never goes live.
        var github = SingleProject();
        StubFileAt(github, "api/Controllers/HealthController.cs", "sha",
            GeneratedHealthController.Replace("[ApiController]", "[ApiController]\n[Authorize]"));
        CaptureUpsert(github, out _);

        var result = await EnsureApiAsync(github);

        Assert.NotNull(result);
        Assert.Null(result.HealthCheckPath);
        // The controller is there: "absent" would tell the user to add a file they already have.
        Assert.Equal(HealthEndpointStatus.NotServedToTheCheck, result.HealthEndpoint);
        Assert.Contains("sign-in", result.HealthEndpointDetail);
    }

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_DoesNotGateOnAHealthControllerAtTheBuildRootOutsideTheEntryProject()
    {
        // A modular monolith keeps only the .sln at the build root; an SDK-style csproj one level
        // down does not compile a controller sitting there, so the route would answer 404 and every
        // release would fail its check with the old version still serving.
        var github = new Mock<IGitHubService>();
        StubFileAnyRef(github, "backend/Controllers/HealthController.cs", GeneratedHealthController);
        CaptureUpsert(github, out _);

        var (unit, snapshot) = Detected(ModularMonolith(), "backend/Shop.Api");
        var result = await Create(github).EnsureDockerfileForUnitAsync(
            "token", Owner, Repo, Branch, unit, snapshot, CancellationToken.None);

        Assert.NotNull(result);
        Assert.Null(result.HealthCheckPath);
    }

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_ReadsTheHealthEndpointAtTheCommitTheDeployBuilds()
    {
        // The deploy is pinned to the commit chosen at trigger time. Branch HEAD can be ahead of it:
        // gating on an endpoint that arrived after the pinned commit fails a release on a 404.
        var dockerfile = await GenerateOnceAsync(SingleProject());

        var github = SingleProject();
        github.Setup(g => g.GetFileMetadataAsync(
                It.IsAny<string>(), Owner, Repo, "api/Dockerfile", Branch, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubFileMetadata(dockerfile, "sha-1"));
        StubFile(github, "api/Controllers/HealthController.cs", GeneratedHealthController);

        var atHeadOnly = await EnsureApiAsync(github, "trigger-sha");

        Assert.NotNull(atHeadOnly);
        Assert.Equal(DockerfileProvisionOutcome.Unchanged, atHeadOnly.Outcome);
        Assert.Null(atHeadOnly.HealthCheckPath);

        StubFileAt(github, "api/Controllers/HealthController.cs", "trigger-sha", GeneratedHealthController);

        var atThePinnedCommit = await EnsureApiAsync(github, "trigger-sha");

        Assert.Equal("/api/v1/health", atThePinnedCommit?.HealthCheckPath);
    }

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_DoesNotGate_WhenTheRouteIsOnlyMentionedInAComment()
    {
        var github = SingleProject();
        StubFileAt(github, "api/Controllers/HealthController.cs", "sha",
            GeneratedHealthController
                .Replace("[Route(\"api/v1/health\")]", "// Was [Route(\"api/v1/health\")]\n[Route(\"api/v1/healthz\")]"));
        CaptureUpsert(github, out _);

        var result = await EnsureApiAsync(github);

        Assert.NotNull(result);
        Assert.Null(result.HealthCheckPath);
        Assert.Equal(HealthEndpointStatus.NotServedToTheCheck, result.HealthEndpoint);
    }

    [Theory]
    [InlineData("api/Program.cs",
        "builder.Services.AddAuthorization(o => o.FallbackPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());",
        "Program.cs")]
    [InlineData("api/Program.cs", "app.MapControllers().RequireAuthorization();", "Program.cs")]
    [InlineData("api/appsettings.json", """{ "AllowedHosts": "shop.example.com" }""", "AllowedHosts")]
    [InlineData("api/appsettings.Production.json", """{ "AllowedHosts": "shop.example.com;www.shop.example.com" }""", "AllowedHosts")]
    public async Task EnsureDockerfileForUnitAsync_DoesNotGate_WhenTheAppWouldRefuseTheCheck(
        string file, string content, string named)
    {
        // Each of these turns the check's anonymous GET to 127.0.0.1 into a 401 or a 400, outside the
        // controller file: every release of the app would fail its check.
        var github = SingleProject();
        StubFileAt(github, "api/Controllers/HealthController.cs", "sha", GeneratedHealthController);
        StubFileAt(github, file, "sha", content);
        CaptureUpsert(github, out _);

        var result = await EnsureApiAsync(github);

        Assert.NotNull(result);
        Assert.Null(result.HealthCheckPath);
        Assert.Equal(HealthEndpointStatus.NotServedToTheCheck, result.HealthEndpoint);
        Assert.Contains(named, result.HealthEndpointDetail);
    }

    [Theory]
    [InlineData("api/Program.cs", "app.MapControllers();")]
    [InlineData("api/appsettings.json", """{ "AllowedHosts": "*" }""")]
    [InlineData("api/appsettings.json", "{ // comments are allowed here\n  \"AllowedHosts\": \"shop.example.com;127.0.0.1\", }")]
    public async Task EnsureDockerfileForUnitAsync_StillGates_WhenTheAppAdmitsTheCheck(string file, string content)
    {
        var github = SingleProject();
        StubFileAt(github, "api/Controllers/HealthController.cs", "sha", GeneratedHealthController);
        StubFileAt(github, file, "sha", content);
        CaptureUpsert(github, out _);

        var result = await EnsureApiAsync(github);

        Assert.Equal("/api/v1/health", result?.HealthCheckPath);
    }

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_AnAllowAnonymousControllerIsReachableDespiteAFallbackPolicy()
    {
        var github = SingleProject();
        StubFileAt(github, "api/Controllers/HealthController.cs", "sha",
            GeneratedHealthController.Replace("[ApiController]", "[ApiController]\n[AllowAnonymous]"));
        StubFileAt(github, "api/Program.cs", "sha",
            "builder.Services.AddAuthorization(o => o.FallbackPolicy = policy);");
        CaptureUpsert(github, out _);

        var result = await EnsureApiAsync(github);

        Assert.Equal("/api/v1/health", result?.HealthCheckPath);
    }


    [Fact]
    public async Task EnsureDockerfileForUnitAsync_StillReturnsTheBuild_WhenTheHealthEndpointCannotBeRead()
    {
        // Advisory on top of advisory: the Dockerfile was already committed, and losing that result
        // (and the commit the deploy must be pinned to) over a failed read of one more file would
        // be the worse outcome. It costs only the gate.
        var github = SingleProject();
        github.Setup(g => g.GetFileContentAsync(
                It.IsAny<string>(), Owner, Repo, "api/Controllers/HealthController.cs", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("GitHub is having a moment"));
        CaptureUpsert(github, out _);

        var result = await EnsureApiAsync(github);

        Assert.NotNull(result);
        Assert.Equal("sha", result.CommitSha);
        Assert.Null(result.HealthCheckPath);
        // Could not look, which is not the same as found nothing: the user must not be told the
        // endpoint is missing from a repository that may well have it.
        Assert.Equal(HealthEndpointStatus.Unreadable, result.HealthEndpoint);
    }

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_ReportsUnreadable_WhenTheAppsSettingsCannotBeRead()
    {
        var github = SingleProject();
        StubFileAt(github, "api/Controllers/HealthController.cs", "sha", GeneratedHealthController);
        github.Setup(g => g.GetFileContentAsync(
                It.IsAny<string>(), Owner, Repo, "api/Program.cs", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("rate limited"));
        CaptureUpsert(github, out _);

        var result = await EnsureApiAsync(github);

        Assert.Null(result?.HealthCheckPath);
        Assert.Equal(HealthEndpointStatus.Unreadable, result?.HealthEndpoint);
    }

    [Fact]
    public async Task EnsureSsrWebsiteDockerfileAsync_GatesOnTheSiteRoot_ForAnImageDeployAtWrote()
    {
        var github = NextApp();
        CaptureUpsert(github, out _);

        var result = await Create(github).EnsureSsrWebsiteDockerfileAsync(
            "token", Owner, Repo, Branch, "apps/web", "next", [], null, null, null, "dist", CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("/", result.HealthCheckPath);
    }

    [Fact]
    public async Task EnsureSsrWebsiteDockerfileAsync_KnowsNoHealthPath_ForAUsersOwnDockerfile()
    {
        var github = NextApp();
        github.Setup(g => g.GetFileMetadataAsync(
                It.IsAny<string>(), Owner, Repo, "apps/web/Dockerfile", Branch, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubFileMetadata(UserNextDockerfile, "sha-user"));

        var result = await Create(github).EnsureSsrWebsiteDockerfileAsync(
            "token", Owner, Repo, Branch, "apps/web", "next", [], null, null, null, "dist", CancellationToken.None);

        Assert.NotNull(result);
        Assert.Null(result.HealthCheckPath);
    }

    private const string UserNextDockerfile = """
        FROM node:20-alpine
        WORKDIR /srv
        COPY . .
        RUN npm ci && npm run build
        EXPOSE 4000
        CMD ["node", "server.js"]
        """;

    private static Mock<IGitHubService> NextApp()
    {
        var github = new Mock<IGitHubService>();
        StubDirectory(github, "apps/web", File("apps/web/package.json"));
        StubFile(github, "apps/web/package.json",
            """{ "name": "web", "dependencies": { "next": "15.0.0" }, "scripts": { "build": "next build" } }""");
        return github;
    }

    private const string WebCsproj =
        """<Project Sdk="Microsoft.NET.Sdk.Web"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>""";

    private static Mock<IGitHubService> SingleProject()
    {
        var github = new Mock<IGitHubService>();
        StubDirectory(github, "api", File("api/My.Api.csproj"));
        StubFile(github, "api/My.Api.csproj", WebCsproj);
        return github;
    }

    /// <summary>The single web project at <c>api/</c>, detected at <paramref name="pinnedSha"/>, provisioned.</summary>
    private static Task<ServerDockerfileResult?> EnsureApiAsync(Mock<IGitHubService> github, string pinnedSha = PinnedSha)
    {
        var (unit, snapshot) = Detected(SnapshotFixture.Repo($"{Owner}/{Repo}")
            .At(pinnedSha)
            .File("api/My.Api.csproj", WebCsproj)
            .Build(), "api");
        return Create(github).EnsureDockerfileForUnitAsync(
            "token", Owner, Repo, Branch, unit, snapshot, CancellationToken.None);
    }

    /// <summary>A modular monolith: the API references its domain project, so the build root is <c>backend/</c>.</summary>
    private static RepositorySnapshot ModularMonolith() => SnapshotFixture.Repo($"{Owner}/{Repo}")
        .At(PinnedSha)
        .File("backend/Shop.Api/Shop.Api.csproj", Web(@"..\Shop.Domain\Shop.Domain.csproj"))
        .File("backend/Shop.Domain/Shop.Domain.csproj", Lib())
        .Build();

    /// <summary>Runs the generator once against an empty repository and returns what it wrote.</summary>
    private static async Task<string> GenerateOnceAsync(Mock<IGitHubService> github)
    {
        var written = CaptureUpsert(github, out _);
        await EnsureApiAsync(github);
        Assert.NotNull(written.Value);
        return written.Value!;
    }



    [Fact]
    public async Task EnsureSsrWebsiteDockerfileAsync_TrustsTheDirectoryTheUserChose()
    {
        // No evidence check when it stays put: the user pointed at this directory, and a framework
        // the detector does not recognise is not a reason to override them.
        var github = new Mock<IGitHubService>();
        StubDirectory(github, "client", File("client/package.json"));
        StubFile(github, "client/package.json",
            """{ "name": "site", "scripts": { "build": "custom-tool build" } }""");

        var written = CaptureUpsert(github, out _);

        var result = await Create(github).EnsureSsrWebsiteDockerfileAsync(
            "token", Owner, Repo, Branch, "client", "next", [], null, null, null, "dist", CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("client", result.BaseDirectory);
        Assert.NotNull(written.Value);
    }


    // Plan item 1.41: the website generator is handed the bound unit's app directory and builds that
    // directory. It no longer asks the layout resolver where the app is, and never descends from it.

    [Fact]
    public async Task EnsureSsrWebsiteDockerfileAsync_ReadsTheAppDirectoryItIsGiven_AndListsNothing()
    {
        var github = new Mock<IGitHubService>();
        StubFileAt(github, "apps/web/package.json", "abc123",
            """{ "name": "web", "dependencies": { "next": "15.0.0" }, "scripts": { "build": "next build" } }""");
        var written = CaptureUpsert(github, out var path);

        var result = await Create(github).EnsureSsrWebsiteDockerfileAsync(
            "token", Owner, Repo, Branch, "apps/web", "next", [], null, null, null, "dist", CancellationToken.None,
            readRef: "abc123");

        Assert.NotNull(result);
        Assert.Equal("apps/web", result.BaseDirectory);
        Assert.Equal("apps/web/Dockerfile", path.Value);
        Assert.NotNull(written.Value);
        github.Verify(g => g.ListAllContentsAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task EnsureSsrWebsiteDockerfileAsync_NeverDescendsBelowTheDirectoryItIsGiven()
    {
        // The descent was the resolver's guess, checked only by asking whether the package.json it
        // landed on looked like the configured framework. The caller now hands over the unit's own
        // directory; with no package.json there, there is nothing to build -- and nothing is guessed.
        var github = new Mock<IGitHubService>();
        StubDirectory(github, "apps", Dir("apps/web"));
        StubDirectory(github, "apps/web", File("apps/web/package.json"));
        StubFile(github, "apps/web/package.json",
            """{ "name": "web", "dependencies": { "next": "15.0.0" }, "scripts": { "build": "next build" } }""");
        CaptureUpsert(github, out _);

        var result = await Create(github).EnsureSsrWebsiteDockerfileAsync(
            "token", Owner, Repo, Branch, "apps", "next", [], null, null, null, "dist", CancellationToken.None);

        Assert.Null(result);
        github.Verify(g => g.GetFileContentAsync(
            It.IsAny<string>(), Owner, Repo, "apps/web/package.json", It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
        github.Verify(g => g.UpsertFileAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    // Plan item 1.16: the .NET server's Dockerfile is generated from the deployable unit detection
    // bound to the target, at the commit the deploy is pinned to. Where the app lives and what its
    // build context is are detection's answers (DD-2, DD-3); the provisioner no longer asks the
    // repository layout resolver, and reads nothing from GitHub to answer them.

    private const string PinnedSha = "feedface00000000000000000000000000000000";

    /// <summary>
    /// D7 under <c>src/</c>: the API references <c>../../shared/Lib</c>. Under the configured folder
    /// (<c>src/Api</c>) the build context cannot see <c>shared/</c>, and restore fails.
    /// </summary>
    private static RepositorySnapshot SharedLibraryTwoLevelsUp() => SnapshotFixture.Repo($"{Owner}/{Repo}")
        .At(PinnedSha)
        .File("src/Api/Api.csproj", Web(@"..\..\shared\Lib\Lib.csproj"))
        .File("shared/Lib/Lib.csproj", Lib())
        .Build();

    // Plan item 2.21: the Node major in a .NET SPA's build stage comes from the SPA's own
    // package.json engines.node, else its .nvmrc or .node-version, read from the snapshot detection
    // read -- never from GitHub. Fixture 10 shape: the SPA proxy template with ClientApp/.

    private static SnapshotFixture SpaApp(string csproj) => SnapshotFixture.Repo($"{Owner}/{Repo}")
        .At(PinnedSha)
        .File("src/Shop.Web/Shop.Web.csproj", csproj)
        .Path("src/Shop.Web/Program.cs");

    private static string AngularPackage(string? engines) =>
        "{ \"name\": \"shop-client\", \"scripts\": { \"build\": \"ng build\" }, "
        + (engines is null ? "" : $"\"engines\": {{ \"node\": \"{engines}\" }}, ")
        + "\"dependencies\": { \"@angular/core\": \"17.0.0\" } }";

    private static async Task<(ServerDockerfileResult? Result, string? Written)> EnsureSpaAsync(SnapshotFixture fixture)
    {
        var github = new Mock<IGitHubService>();
        var written = CaptureUpsert(github, out _);
        var (unit, snapshot) = Detected(fixture.Build(), "src/Shop.Web");
        var result = await Create(github).EnsureDockerfileForUnitAsync(
            "token", Owner, Repo, Branch, unit, snapshot, CancellationToken.None);
        github.Verify(g => g.GetFileContentAsync(
            It.IsAny<string>(), Owner, Repo, It.Is<string>(p => p.Contains("ClientApp")), It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Never);
        return (result, written.Value);
    }

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_SpaWhosePackageJsonAsksForNode20_BuildsItUnderNode20()
    {
        var (result, written) = await EnsureSpaAsync(SpaApp(DotnetSpaClientMapperTests.SpaProxyCsproj())
            .File("src/Shop.Web/ClientApp/package.json", AngularPackage(">=20")));

        Assert.NotNull(result);
        Assert.Contains("COPY --from=node:20-bookworm-slim /usr/local/bin/node", written);
        Assert.DoesNotContain("node:22", written, StringComparison.Ordinal);
        Assert.Contains("The SPA build uses Node 20, from src/Shop.Web/ClientApp/package.json.", result.Notice);
    }

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_SpaWithAnNvmrc_UsesItsMajor()
    {
        var (result, written) = await EnsureSpaAsync(SpaApp(DotnetSpaClientMapperTests.SpaProxyCsproj())
            .File("src/Shop.Web/ClientApp/package.json", AngularPackage(null))
            .File("src/Shop.Web/ClientApp/.nvmrc", "v18.19.0\n"));

        Assert.NotNull(result);
        Assert.Contains("COPY --from=node:18-bookworm-slim /usr/local/bin/node", written);
        Assert.Contains("The SPA build uses Node 18, from src/Shop.Web/ClientApp/.nvmrc.", result.Notice);
    }

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_SpaAskingForANodeWithNoImage_KeepsNode22AndSaysWhy()
    {
        var (result, written) = await EnsureSpaAsync(SpaApp(DotnetSpaClientMapperTests.SpaProxyCsproj())
            .File("src/Shop.Web/ClientApp/package.json", AngularPackage("16.x")));

        Assert.NotNull(result);
        Assert.Contains("COPY --from=node:22-bookworm-slim /usr/local/bin/node", written);
        Assert.Contains(
            "The SPA build uses Node 22: src/Shop.Web/ClientApp/package.json asks for Node 16, which has no bookworm-slim image.",
            result.Notice);
    }

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_SpaDeclaringNothing_KeepsNode22AndSaysSo()
    {
        var (result, written) = await EnsureSpaAsync(SpaApp(DotnetSpaClientMapperTests.SpaProxyCsproj())
            .File("src/Shop.Web/ClientApp/package.json", AngularPackage(null)));

        Assert.NotNull(result);
        Assert.Contains("COPY --from=node:22-bookworm-slim /usr/local/bin/node", written);
        Assert.Contains("The SPA build uses Node 22: src/Shop.Web/ClientApp/package.json declares no engines.node.", result.Notice);
    }

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_SpaWithAnLtsAliasNvmrc_KeepsNode22AndNamesTheAlias()
    {
        // lts/* resolves to a release only when nvm runs; it names no major DeployAt can pin.
        var (result, written) = await EnsureSpaAsync(SpaApp(DotnetSpaClientMapperTests.SpaProxyCsproj())
            .File("src/Shop.Web/ClientApp/package.json", AngularPackage(null))
            .File("src/Shop.Web/ClientApp/.nvmrc", "lts/*\n"));

        Assert.NotNull(result);
        Assert.Contains("COPY --from=node:22-bookworm-slim /usr/local/bin/node", written);
        Assert.Contains(
            "The SPA build uses Node 22: src/Shop.Web/ClientApp/package.json declares no engines.node. "
            + "src/Shop.Web/ClientApp/.nvmrc names 'lts/*', which is not a Node version number.",
            result.Notice);
    }

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_SpaPackageJsonListedButNotRead_SaysItCouldNotLook()
    {
        // "Could not look" is not "declares nothing": the line must not tell the user their file is empty.
        var (result, written) = await EnsureSpaAsync(SpaApp(DotnetSpaClientMapperTests.SpaProxyCsproj())
            .Path("src/Shop.Web/ClientApp/package.json")
            .File("src/Shop.Web/ClientApp/.nvmrc", "20\n"));

        Assert.NotNull(result);
        Assert.Contains("COPY --from=node:22-bookworm-slim /usr/local/bin/node", written);
        Assert.Contains("The SPA build uses Node 22: src/Shop.Web/ClientApp/package.json could not be read (FileNotRead).", result.Notice);
        Assert.DoesNotContain("declares no", result.Notice, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_CsprojWithoutASpa_HasNoNodeStageAndNoLine()
    {
        var (result, written) = await EnsureSpaAsync(SpaApp(WebCsproj)
            .File("src/Shop.Web/ClientApp/package.json", AngularPackage(">=20")));

        Assert.NotNull(result);
        Assert.DoesNotContain("node:", written, StringComparison.Ordinal);
        Assert.DoesNotContain("SPA build", result.Notice ?? string.Empty, StringComparison.Ordinal);
    }

    /// <summary>
    /// The Applyat shape: the project file sets no TargetFramework, a root Directory.Build.props sets
    /// net10.0 for every project, and global.json pins SDK 10.0.102.
    /// </summary>
    private static SnapshotFixture FrameworkFromBuildProps(string globalJson = """{ "sdk": { "version": "10.0.102" } }""") =>
        SnapshotFixture.Repo($"{Owner}/{Repo}")
            .At(PinnedSha)
            .File("Directory.Build.props",
                """<Project><PropertyGroup><TargetFramework>net10.0</TargetFramework><Nullable>enable</Nullable></PropertyGroup></Project>""")
            .File("global.json", globalJson)
            .File("src/Applyat.Api/Applyat.Api.csproj", """<Project Sdk="Microsoft.NET.Sdk.Web"></Project>""");

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_TargetFrameworkFromDirectoryBuildProps_BuildsOnThatSdk()
    {
        // Applyat's first deploy (2026-12-10): net10.0 lived in Directory.Build.props, the generator
        // read only the csproj, fell back to 8 without a word, and the build failed with "Requested SDK
        // version: 10.0.102 ... Installed SDKs:" -- on the first deploy and on every regeneration after.
        var github = new Mock<IGitHubService>();
        var written = CaptureUpsert(github, out _);
        var (unit, snapshot) = Detected(FrameworkFromBuildProps().Build(), "src/Applyat.Api");

        var result = await Create(github).EnsureDockerfileForUnitAsync(
            "token", Owner, Repo, Branch, unit, snapshot, CancellationToken.None);

        Assert.NotNull(result);
        Assert.Contains("FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build", written.Value);
        Assert.Contains("FROM mcr.microsoft.com/dotnet/aspnet:10.0", written.Value);
        Assert.Contains("dotnet-ef --version 10.*", written.Value);
        Assert.Contains(".NET 10", result.Notice);
        Assert.Contains("Directory.Build.props", result.Notice);
    }

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_GlobalJsonPinningANewerSdk_BuildsOnThatSdkAndRunsOnTheTarget()
    {
        // A net8.0 app may pin a newer SDK in global.json; the build stage must have that SDK, while
        // the runtime image stays on the framework the app targets.
        var github = new Mock<IGitHubService>();
        var written = CaptureUpsert(github, out _);
        var (unit, snapshot) = Detected(SnapshotFixture.Repo($"{Owner}/{Repo}")
            .At(PinnedSha)
            .File("global.json", """{ "sdk": { "version": "10.0.102", "rollForward": "latestFeature" } }""")
            .File("api/My.Api.csproj", WebCsproj)
            .Build(), "api");

        var result = await Create(github).EnsureDockerfileForUnitAsync(
            "token", Owner, Repo, Branch, unit, snapshot, CancellationToken.None);

        Assert.NotNull(result);
        Assert.Contains("FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build", written.Value);
        Assert.Contains("FROM mcr.microsoft.com/dotnet/aspnet:8.0", written.Value);
    }

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_NoTargetFrameworkAnywhere_SaysItCouldNotTell()
    {
        // The fallback stays .NET 8, but it is now said where the user reads: a silent default is how
        // a wrong image looked like a decision.
        var github = new Mock<IGitHubService>();
        CaptureUpsert(github, out _);
        var (unit, snapshot) = Detected(SnapshotFixture.Repo($"{Owner}/{Repo}")
            .At(PinnedSha)
            .File("api/My.Api.csproj", """<Project Sdk="Microsoft.NET.Sdk.Web"></Project>""")
            .Build(), "api");

        var result = await Create(github).EnsureDockerfileForUnitAsync(
            "token", Owner, Repo, Branch, unit, snapshot, CancellationToken.None);

        Assert.NotNull(result);
        Assert.Contains("could not tell", result.Notice);
        Assert.Contains(".NET 8", result.Notice);
    }

    private static (DeployableUnit Unit, RepositorySnapshot Snapshot) Detected(RepositorySnapshot snapshot, string appRoot)
    {
        var result = new DetectionPipeline().Detect(snapshot, []);
        return (Assert.Single(result.Deployables, d => d.AppRoot == appRoot), snapshot);
    }

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_D7_WritesAtTheCommonRoot_AndPublishesTheApiByItsPathFromThere()
    {
        var github = new Mock<IGitHubService>();
        var written = CaptureUpsert(github, out var path);
        var (unit, snapshot) = Detected(SharedLibraryTwoLevelsUp(), "src/Api");

        var result = await Create(github).EnsureDockerfileForUnitAsync(
            "token", Owner, Repo, Branch, unit, snapshot, CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("", result.BaseDirectory);
        Assert.Equal("/Dockerfile", result.DockerfileLocation);
        Assert.Equal(DockerfileProvisionOutcome.Created, result.Outcome);
        Assert.Equal("Dockerfile", path.Value);
        Assert.Contains("RUN dotnet publish src/Api/Api.csproj ", written.Value);
        Assert.Contains("exec dotnet Api.dll", written.Value);
    }


    [Fact]
    public async Task EnsureDockerfileForUnitAsync_D6_PublishesTheAppProject_NotTheTestProjectBesideIt()
    {
        var github = new Mock<IGitHubService>();
        var written = CaptureUpsert(github, out var path);
        var (unit, snapshot) = Detected(SnapshotFixture.Repo($"{Owner}/{Repo}")
            .At(PinnedSha)
            .File("App/App.Tests.csproj", Test("App.csproj"))
            .File("App/App.csproj", Web())
            .Build(), "App");

        var result = await Create(github).EnsureDockerfileForUnitAsync(
            "token", Owner, Repo, Branch, unit, snapshot, CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("App", result.BaseDirectory);
        Assert.Equal("App/Dockerfile", path.Value);
        Assert.Contains("RUN dotnet publish App.csproj ", written.Value);
        Assert.DoesNotContain("App.Tests", written.Value);
    }

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_Fixture11_BuildsFromBackendSrc()
    {
        var github = new Mock<IGitHubService>();
        var written = CaptureUpsert(github, out var path);
        var (unit, snapshot) = Detected(Fixture11(), "backend/src/YemenHub.Api");

        var result = await Create(github).EnsureDockerfileForUnitAsync(
            "token", Owner, Repo, Branch, unit, snapshot, CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("backend/src", result.BaseDirectory);
        Assert.Equal("backend/src/Dockerfile", path.Value);
        Assert.Contains("RUN dotnet publish YemenHub.Api/YemenHub.Api.csproj ", written.Value);
    }

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_ReadsTheProjectFileFromTheSnapshot_NotFromGitHub()
    {
        var github = new Mock<IGitHubService>();
        CaptureUpsert(github, out _);
        var (unit, snapshot) = Detected(Fixture11(), "backend/src/YemenHub.Api");

        var result = await Create(github).EnsureDockerfileForUnitAsync(
            "token", Owner, Repo, Branch, unit, snapshot, CancellationToken.None);

        Assert.NotNull(result);
        github.Verify(g => g.GetFileContentAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.Is<string>(p => p.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)),
            It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
        github.Verify(g => g.ListAllContentsAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_LooksForTheHealthEndpointAtThePinnedCommit_WhenNothingWasCommitted()
    {
        var github = new Mock<IGitHubService>();
        var (unit, snapshot) = Detected(Fixture11(), "backend/src/YemenHub.Api");
        var current = DotnetServerDockerfile.Build(
            "backend/src", "backend/src/YemenHub.Api",
            snapshot.Files["backend/src/YemenHub.Api/YemenHub.Api.csproj"].Text, "YemenHub.Api.csproj");
        github.Setup(g => g.GetFileMetadataAsync(
                It.IsAny<string>(), Owner, Repo, "backend/src/Dockerfile", Branch, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubFileMetadata(GeneratedDockerfile.WithMarker(current), "blob"));

        var result = await Create(github).EnsureDockerfileForUnitAsync(
            "token", Owner, Repo, Branch, unit, snapshot, CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(DockerfileProvisionOutcome.Unchanged, result.Outcome);
        github.Verify(g => g.GetFileContentAsync(
            It.IsAny<string>(), Owner, Repo,
            $"backend/src/YemenHub.Api/{GeneratedHealthEndpoint.ControllerFile}", snapshot.CommitSha, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_AUsersOwnDockerfile_IsUsedAsItIs_OnTheUnitsPort()
    {
        // Mirqab's shape: a root Dockerfile the user wrote, building the API under src/. Detection
        // already read it at the pinned commit; nothing is looked up, nothing is written.
        var github = new Mock<IGitHubService>();
        var (unit, snapshot) = Detected(SnapshotFixture.Repo($"{Owner}/{Repo}")
            .At(PinnedSha)
            .File("Dockerfile", """
                FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
                WORKDIR /src
                COPY . .
                RUN dotnet publish src/Mirqab.Api/Mirqab.Api.csproj -c Release -o /app

                FROM mcr.microsoft.com/dotnet/aspnet:8.0
                WORKDIR /app
                COPY --from=build /app .
                EXPOSE 5000
                ENTRYPOINT ["dotnet", "Mirqab.Api.dll"]
                """)
            .File("src/Mirqab.Api/Mirqab.Api.csproj", Web(@"..\Mirqab.Domain\Mirqab.Domain.csproj"))
            .File("src/Mirqab.Domain/Mirqab.Domain.csproj", Lib())
            .Build(), "src/Mirqab.Api");
        Assert.Equal(Builder.UserDockerfile, unit.Build.Builder.Value);

        var result = await Create(github).EnsureDockerfileForUnitAsync(
            "token", Owner, Repo, Branch, unit, snapshot, CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(DockerfileProvisionOutcome.UserOwned, result.Outcome);
        Assert.Equal("", result.BaseDirectory);
        Assert.Equal("/Dockerfile", result.DockerfileLocation);
        Assert.Equal(5000, result.ExposedPort);
        Assert.Equal(5000, result.DeclaredPort);
        Assert.Null(result.CommitSha);
        Assert.StartsWith("Using your Dockerfile at Dockerfile", result.Notice);
        github.Verify(g => g.GetFileMetadataAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
        github.Verify(g => g.UpsertFileAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_AUsersDockerfileWithNoExpose_FallsBackToTheGeneratorsPort_WithNoDeclaredPort()
    {
        var github = new Mock<IGitHubService>();
        var (unit, snapshot) = Detected(SnapshotFixture.Repo($"{Owner}/{Repo}")
            .At(PinnedSha)
            .File("api/Dockerfile", "FROM mcr.microsoft.com/dotnet/aspnet:8.0\nWORKDIR /app\nCOPY . .\nENTRYPOINT [\"dotnet\", \"Api.dll\"]\n")
            .File("api/Api.csproj", Web())
            .Build(), "api");
        Assert.Equal(Builder.UserDockerfile, unit.Build.Builder.Value);
        Assert.NotEqual(DetectionStatus.Detected, unit.Run.Port.Status);

        var result = await Create(github).EnsureDockerfileForUnitAsync(
            "token", Owner, Repo, Branch, unit, snapshot, CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(DockerfileProvisionOutcome.UserOwned, result.Outcome);
        Assert.Equal("api", result.BaseDirectory);
        Assert.Equal("/Dockerfile", result.DockerfileLocation);
        Assert.Equal(DotnetServerDockerfile.ContainerPort, result.ExposedPort);
        Assert.Null(result.DeclaredPort);
        github.VerifyNoOtherCalls();
    }

    // Plan item 2.17: the release health gate reads what the user's Dockerfile says about Docker's
    // own HEALTHCHECK, from the same text the port was read from -- never a second read.

    private static RepositorySnapshot UsersDotnetDockerfileWith(string healthcheckLine) =>
        SnapshotFixture.Repo($"{Owner}/{Repo}")
            .At(PinnedSha)
            .File("api/Dockerfile",
                "FROM mcr.microsoft.com/dotnet/aspnet:8.0\nWORKDIR /app\nCOPY . .\nEXPOSE 8080\n"
                + healthcheckLine + "\nENTRYPOINT [\"dotnet\", \"Api.dll\"]\n")
            .File("api/Api.csproj", Web())
            .Build();

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_AUsersOwnDockerfile_CarriesTheHealthcheckTheSnapshotHolds()
    {
        var github = new Mock<IGitHubService>();
        var (unit, snapshot) = Detected(
            UsersDotnetDockerfileWith("HEALTHCHECK --interval=10s CMD curl -f http://localhost:8080/health || exit 1"), "api");
        Assert.Equal(Builder.UserDockerfile, unit.Build.Builder.Value);

        var result = await Create(github).EnsureDockerfileForUnitAsync(
            "token", Owner, Repo, Branch, unit, snapshot, CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(DockerfileProvisionOutcome.UserOwned, result.Outcome);
        Assert.Equal(DockerfileHealthcheck.Declared, result.Healthcheck);
        github.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_AUsersOwnDockerfileWithNoHealthcheck_IsAbsent()
    {
        var (unit, snapshot) = Detected(UsersDotnetDockerfileWith("# no healthcheck here"), "api");

        var result = await Create(new Mock<IGitHubService>()).EnsureDockerfileForUnitAsync(
            "token", Owner, Repo, Branch, unit, snapshot, CancellationToken.None);

        Assert.Equal(DockerfileHealthcheck.Absent, result?.Healthcheck);
    }

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_AUsersOwnDockerfileTheSnapshotDidNotRead_IsUnreadable()
    {
        // "Could not look" is not "declares none": a snapshot that holds no text for the file must
        // not tell the user their Dockerfile lacks a HEALTHCHECK.
        var github = new Mock<IGitHubService>();
        var (unit, read) = Detected(UsersDotnetDockerfileWith("HEALTHCHECK CMD true"), "api");
        var unreadDockerfile = read with
        {
            Files = read.Files.Where(f => f.Key != "api/Dockerfile").ToDictionary(f => f.Key, f => f.Value)
        };

        var result = await Create(github).EnsureDockerfileForUnitAsync(
            "token", Owner, Repo, Branch, unit, unreadDockerfile, CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(DockerfileProvisionOutcome.UserOwned, result.Outcome);
        Assert.Equal(DockerfileHealthcheck.Unreadable, result.Healthcheck);
        github.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task EnsureSsrWebsiteDockerfileAsync_AUsersOwnDockerfile_CarriesTheHealthcheckOfTheCommitBeingBuilt()
    {
        // The branch's copy has none; the pinned commit the deploy builds does. The image that runs
        // is the pinned one, so that is the answer.
        var github = new Mock<IGitHubService>();
        github.Setup(g => g.ListAllContentsAsync(
                It.IsAny<string>(), Owner, Repo, "apps/web", "abc123", It.IsAny<CancellationToken>()))
            .ReturnsAsync([File("apps/web/package.json")]);
        StubFileAt(github, "apps/web/package.json", "abc123",
            """{ "name": "web", "dependencies": { "next": "15.0.0" }, "scripts": { "build": "next build" } }""");
        github.Setup(g => g.GetFileMetadataAsync(
                It.IsAny<string>(), Owner, Repo, "apps/web/Dockerfile", Branch, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubFileMetadata(UserNextDockerfile, "sha-head"));
        github.Setup(g => g.GetFileMetadataAsync(
                It.IsAny<string>(), Owner, Repo, "apps/web/Dockerfile", "abc123", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubFileMetadata(
                UserNextDockerfile.Replace("EXPOSE 4000", "EXPOSE 4000\nHEALTHCHECK CMD wget -qO- http://127.0.0.1:4000/ || exit 1"),
                "sha-pinned"));

        var result = await Create(github).EnsureSsrWebsiteDockerfileAsync(
            "token", Owner, Repo, Branch, "apps/web", "next", [], null, null, null, "dist", CancellationToken.None,
            readRef: "abc123");

        Assert.NotNull(result);
        Assert.Equal(DockerfileProvisionOutcome.UserOwned, result.Outcome);
        Assert.Equal(DockerfileHealthcheck.Declared, result.Healthcheck);
    }

    [Fact]
    public async Task EnsureSsrWebsiteDockerfileAsync_AUsersOwnDockerfileWithNoHealthcheck_IsAbsent()
    {
        var github = NextApp();
        github.Setup(g => g.GetFileMetadataAsync(
                It.IsAny<string>(), Owner, Repo, "apps/web/Dockerfile", Branch, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubFileMetadata(UserNextDockerfile, "sha-user"));

        var result = await Create(github).EnsureSsrWebsiteDockerfileAsync(
            "token", Owner, Repo, Branch, "apps/web", "next", [], null, null, null, "dist", CancellationToken.None);

        Assert.Equal(DockerfileProvisionOutcome.UserOwned, result?.Outcome);
        Assert.Equal(DockerfileHealthcheck.Absent, result?.Healthcheck);
    }

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_ReturnsNull_ForAUnitThatIsNotDotnet()
    {
        var github = new Mock<IGitHubService>();
        var (unit, snapshot) = Detected(SnapshotFixture.Repo($"{Owner}/{Repo}")
            .At(PinnedSha)
            .File("api/package.json", """{"name":"api","scripts":{"start":"node index.js"},"dependencies":{"express":"^4"}}""")
            .Path("api/package-lock.json")
            .Path("api/index.js")
            .Build(), "api");

        var result = await Create(github).EnsureDockerfileForUnitAsync(
            "token", Owner, Repo, Branch, unit, snapshot, CancellationToken.None);

        Assert.Null(result);
        github.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_ReturnsNullAndSaysSo_WhenTheSnapshotHoldsNoProjectFileText()
    {
        var github = new Mock<IGitHubService>();
        var (unit, _) = Detected(SharedLibraryTwoLevelsUp(), "src/Api");
        var withoutText = SnapshotFixture.Repo($"{Owner}/{Repo}").At(PinnedSha)
            .Path("src/Api/Api.csproj")
            .Build();
        var logger = new CountingLogger<ServerDockerfileProvisioner>();
        var provisioner = new ServerDockerfileProvisioner(github.Object, logger);

        string? declined = null;
        var result = await provisioner.EnsureDockerfileForUnitAsync(
            "token", Owner, Repo, Branch, unit, withoutText, CancellationToken.None, reason => declined = reason);

        Assert.Null(result);
        Assert.Equal(1, logger.Warnings);
        Assert.Contains("holds no text for src/Api/Api.csproj", declined);
        github.VerifyNoOtherCalls();
    }

    /// <summary>
    /// A root Next.js site with its own Dockerfile, beside an API that references
    /// <c>../../shared/Lib</c>. The API's build context widens to the root, where the site's
    /// Dockerfile already is: detection gives that file to the website, never to the server.
    /// </summary>
    private static RepositorySnapshot WebsiteDockerfileAtTheWidenedRoot() =>
        WebsiteDockerfileAt(SnapshotFixture.Repo($"{Owner}/{Repo}").At(PinnedSha)).Build();

    private static SnapshotFixture WebsiteDockerfileAt(SnapshotFixture fixture) => fixture
        .File("package.json", """{"name":"site","scripts":{"build":"next build","start":"next start"},"dependencies":{"next":"14.2.0","react":"18.2.0"}}""")
        .Path("package-lock.json")
        .File("Dockerfile", """
            FROM node:20-alpine
            WORKDIR /app
            COPY . .
            RUN npm ci && npm run build
            EXPOSE 3000
            CMD ["npm", "start"]
            """)
        .File("src/Api/Api.csproj", Web(@"..\..\shared\Lib\Lib.csproj"))
        .File("shared/Lib/Lib.csproj", Lib());

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_AnotherAppsDockerfileAtTheWidenedRoot_IsNeverAdoptedForTheServer()
    {
        // Review finding on 1.16: the marker check alone saw the site's Dockerfile at the server's
        // new context root as "the user's", and the API was built from the frontend's image on port
        // 3000 -- with a notice telling the user to delete their site's Dockerfile. DeployAt's goes
        // beside the project instead; the build still sees the whole repository.
        var github = new Mock<IGitHubService>();
        var written = CaptureUpsert(github, out var path);
        github.Setup(g => g.GetFileMetadataAsync(
                It.IsAny<string>(), Owner, Repo, "Dockerfile", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubFileMetadata(WebsiteDockerfileAtTheWidenedRoot().Files["Dockerfile"].Text, "site-blob"));
        var (unit, snapshot) = Detected(WebsiteDockerfileAtTheWidenedRoot(), "src/Api");
        Assert.Equal(Builder.OwnedDockerfile, unit.Build.Builder.Value);
        Assert.Equal("", unit.Build.BuildContext.Value);

        var result = await Create(github).EnsureDockerfileForUnitAsync(
            "token", Owner, Repo, Branch, unit, snapshot, CancellationToken.None);

        Assert.NotNull(result);
        Assert.NotEqual(DockerfileProvisionOutcome.UserOwned, result.Outcome);
        Assert.Equal("", result.BaseDirectory);
        Assert.Equal("/src/Api/Dockerfile", result.DockerfileLocation);
        Assert.Equal(DotnetServerDockerfile.ContainerPort, result.ExposedPort);
        Assert.Null(result.DeclaredPort);
        Assert.Equal("src/Api/Dockerfile", path.Value);
        Assert.Contains("RUN dotnet publish src/Api/Api.csproj ", written.Value);
        Assert.DoesNotContain("delete the file", result.Notice ?? string.Empty);
        Assert.Contains("Dockerfile is not this server's Dockerfile", result.Notice);
        github.Verify(g => g.UpsertFileAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), "Dockerfile",
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_DeclinesAndSaysWhy_WhenEveryPlaceForItsDockerfileIsTaken()
    {
        var github = new Mock<IGitHubService>();
        // The unit as detection bound it, judged against a commit where the project's own folder
        // also holds a Dockerfile that is not DeployAt's.
        var (unit, _) = Detected(WebsiteDockerfileAtTheWidenedRoot(), "src/Api");
        var snapshot = WebsiteDockerfileAt(SnapshotFixture.Repo($"{Owner}/{Repo}").At(PinnedSha))
            .File("src/Api/Dockerfile", "FROM scratch\n")
            .Build();
        string? declined = null;

        var result = await Create(github).EnsureDockerfileForUnitAsync(
            "token", Owner, Repo, Branch, unit, snapshot, CancellationToken.None, reason => declined = reason);

        Assert.Null(result);
        Assert.NotNull(declined);
        Assert.Contains("Dockerfile and src/Api/Dockerfile", declined);
        github.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_ABranchDockerfileThePinnedCommitDoesNotHave_IsNotAdoptedEither()
    {
        // Detection read the pinned commit and found nothing at the context root; a Dockerfile that
        // appeared on the branch since is not what Coolify builds, and may be another app's.
        var github = new Mock<IGitHubService>();
        github.Setup(g => g.GetFileMetadataAsync(
                It.IsAny<string>(), Owner, Repo, "Dockerfile", Branch, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubFileMetadata("FROM node:20-alpine\nEXPOSE 3000\n", "blob"));
        var (unit, snapshot) = Detected(SharedLibraryTwoLevelsUp(), "src/Api");
        string? declined = null;

        var result = await Create(github).EnsureDockerfileForUnitAsync(
            "token", Owner, Repo, Branch, unit, snapshot, CancellationToken.None, reason => declined = reason);

        Assert.Null(result);
        Assert.StartsWith("Dockerfile on main is a Dockerfile DeployAt did not write", declined);
        github.Verify(g => g.UpsertFileAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_AUsersDockerfile_RunsOnThePortTheUserChose()
    {
        var github = new Mock<IGitHubService>();
        var (detected, snapshot) = Detected(SnapshotFixture.Repo($"{Owner}/{Repo}")
            .At(PinnedSha)
            .File("api/Dockerfile", "FROM mcr.microsoft.com/dotnet/aspnet:8.0\nWORKDIR /app\nCOPY . .\nENTRYPOINT [\"dotnet\", \"Api.dll\"]\n")
            .File("api/Api.csproj", Web())
            .Build(), "api");
        var unit = detected with { Run = detected.Run with { Port = DetectedValue<int>.UserSet(5005, [], false) } };

        var result = await Create(github).EnsureDockerfileForUnitAsync(
            "token", Owner, Repo, Branch, unit, snapshot, CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(5005, result.ExposedPort);
        Assert.Equal(5005, result.DeclaredPort);
    }

    // Plan item 2.15: when the build context moves, DeployAt's Dockerfile at the old place is deleted
    // in the same commit that writes the new one. Left behind, it misled the user ("which one does
    // Coolify build?") and later detection, which reads a marked Dockerfile as the unit's own.

    private const string OldServerDockerfile = "src/Api/Dockerfile";

    private static string MarkedDockerfile(string body = "FROM scratch\n# an older generation\n") =>
        GeneratedDockerfile.Marker + "\n" + body;

    private static void StubBranchFile(Mock<IGitHubService> github, string path, string content, string sha = "old-blob") =>
        github.Setup(g => g.GetFileMetadataAsync(It.IsAny<string>(), Owner, Repo, path, Branch, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubFileMetadata(content, sha));

    /// <summary>Captures the one CommitChangesAsync call: its message, files and deletions.</summary>
    private static StrongBox<(string Message, IReadOnlyList<(string Path, string Content)> Files, IReadOnlyList<string> Deletions)?>
        CaptureCommitChanges(Mock<IGitHubService> github)
    {
        var captured = new StrongBox<(string, IReadOnlyList<(string, string)>, IReadOnlyList<string>)?>(null);
        github.Setup(g => g.CommitChangesAsync(
                It.IsAny<string>(), Owner, Repo, Branch, It.IsAny<string>(),
                It.IsAny<IReadOnlyList<(string, string)>>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback((string _, string _, string _, string _, string message,
                       IReadOnlyList<(string, string)> files, IReadOnlyList<string> deletions, CancellationToken _) =>
                captured.Value = (message, files, deletions))
            .ReturnsAsync("move-commit");
        return captured!;
    }

    private static Task<ServerDockerfileResult?> EnsureWidenedApiAsync(
        Mock<IGitHubService> github,
        string? previousDockerfilePath,
        IReadOnlyCollection<string>? otherUnitsDockerfilePaths = null,
        Microsoft.Extensions.Logging.ILogger<ServerDockerfileProvisioner>? logger = null)
    {
        var (unit, snapshot) = Detected(SharedLibraryTwoLevelsUp(), "src/Api");
        Assert.Equal("", unit.Build.BuildContext.Value);
        return new ServerDockerfileProvisioner(github.Object, logger ?? NullLogger<ServerDockerfileProvisioner>.Instance)
            .EnsureDockerfileForUnitAsync(
                "token", Owner, Repo, Branch, unit, snapshot, CancellationToken.None,
                previousDockerfilePath: previousDockerfilePath,
                otherUnitsDockerfilePaths: otherUnitsDockerfilePaths);
    }

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_ContextMoved_WritesTheNewAndDeletesDeployAtsOldInOneCommit()
    {
        var github = new Mock<IGitHubService>();
        StubBranchFile(github, OldServerDockerfile, MarkedDockerfile());
        var commit = CaptureCommitChanges(github);

        var result = await EnsureWidenedApiAsync(github, OldServerDockerfile);

        Assert.NotNull(result);
        Assert.Equal(DockerfileProvisionOutcome.Created, result.Outcome);
        Assert.Equal("move-commit", result.CommitSha);
        Assert.Equal(OldServerDockerfile, result.RemovedDockerfilePath);
        Assert.NotNull(commit.Value);
        var (message, files, deletions) = commit.Value!.Value;
        var written = Assert.Single(files);
        Assert.Equal("Dockerfile", written.Path);
        Assert.StartsWith(GeneratedDockerfile.Marker, written.Content);
        Assert.Equal([OldServerDockerfile], deletions);
        Assert.StartsWith(
            "Move Dockerfile for Coolify deployment from src/Api/Dockerfile to Dockerfile (generated by DeployAt)",
            message);
        Assert.Contains(
            "Removed src/Api/Dockerfile: DeployAt generated it, and the build now runs from the repository root.",
            message);
        github.Verify(g => g.UpsertFileAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_ContextMoved_AnOldFileDeployAtDidNotWrite_IsLeftInPlace()
    {
        var github = new Mock<IGitHubService>();
        StubBranchFile(github, OldServerDockerfile, "FROM mcr.microsoft.com/dotnet/aspnet:8.0\nCOPY . .\n");
        var written = CaptureUpsert(github, out var path);
        var logger = new CapturingLogger<ServerDockerfileProvisioner>();

        var result = await EnsureWidenedApiAsync(github, OldServerDockerfile, logger: logger);

        Assert.NotNull(result);
        Assert.Null(result.RemovedDockerfilePath);
        Assert.Equal("Dockerfile", path.Value);
        Assert.NotNull(written.Value);
        Assert.Contains(logger.Messages, m => m.Contains("Left src/Api/Dockerfile in place: DeployAt did not write it."));
        github.Verify(g => g.CommitChangesAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<IReadOnlyList<(string, string)>>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_ContextMoved_AnOldFileFromTheLegacyGenerators_IsDeleted()
    {
        var github = new Mock<IGitHubService>();
        StubBranchFile(github, OldServerDockerfile,
            "# Generated by DeployAI. The build context is this directory so the sibling projects the\nFROM scratch\n");
        var commit = CaptureCommitChanges(github);

        var result = await EnsureWidenedApiAsync(github, OldServerDockerfile);

        Assert.NotNull(result);
        Assert.NotNull(commit.Value);
        Assert.Equal([OldServerDockerfile], commit.Value!.Value.Deletions);
    }

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_SamePathAsBefore_DeletesNothing()
    {
        var github = SingleProject();
        StubBranchFile(github, "api/Dockerfile", MarkedDockerfile());
        CaptureUpsert(github, out var path);

        var result = await Create(github).EnsureDockerfileForUnitAsync(
            "token", Owner, Repo, Branch,
            Detected(SnapshotFixture.Repo($"{Owner}/{Repo}").At(PinnedSha).File("api/My.Api.csproj", WebCsproj).Build(), "api").Unit,
            SnapshotFixture.Repo($"{Owner}/{Repo}").At(PinnedSha).File("api/My.Api.csproj", WebCsproj).Build(),
            CancellationToken.None,
            previousDockerfilePath: "/api/Dockerfile");

        Assert.NotNull(result);
        Assert.Equal("api/Dockerfile", path.Value);
        Assert.Null(result.RemovedDockerfilePath);
        github.Verify(g => g.CommitChangesAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<IReadOnlyList<(string, string)>>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_OldFileAlreadyGone_AndNewUnchanged_CommitsNothing()
    {
        // Idempotence: the deploy after a move finds the old file gone and the new one current.
        var current = await GenerateWidenedOnceAsync();
        var github = new Mock<IGitHubService>();
        StubBranchFile(github, "Dockerfile", current, "new-blob");

        var result = await EnsureWidenedApiAsync(github, OldServerDockerfile);

        Assert.NotNull(result);
        Assert.Equal(DockerfileProvisionOutcome.Unchanged, result.Outcome);
        Assert.Null(result.CommitSha);
        github.Verify(g => g.CommitChangesAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<IReadOnlyList<(string, string)>>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()), Times.Never);
        github.Verify(g => g.UpsertFileAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_NewUnchanged_ButTheOrphanStillThere_MakesADeleteOnlyCommit()
    {
        // A move whose delete never landed (written before this item, or a deploy that wrote the new
        // file and then failed) is still cleaned up -- the fix reaches resources that already exist.
        var current = await GenerateWidenedOnceAsync();
        var github = new Mock<IGitHubService>();
        StubBranchFile(github, "Dockerfile", current, "new-blob");
        StubBranchFile(github, OldServerDockerfile, MarkedDockerfile());
        var commit = CaptureCommitChanges(github);

        var result = await EnsureWidenedApiAsync(github, OldServerDockerfile);

        Assert.NotNull(result);
        Assert.Equal(DockerfileProvisionOutcome.Unchanged, result.Outcome);
        Assert.Equal("move-commit", result.CommitSha);
        Assert.NotNull(commit.Value);
        var (message, files, deletions) = commit.Value!.Value;
        Assert.Empty(files);
        Assert.Equal([OldServerDockerfile], deletions);
        Assert.Equal("Remove DeployAt's old Dockerfile at src/Api/Dockerfile; the build uses Dockerfile", message);
    }

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_OldPathIsAnotherUnitsDockerfile_IsKept()
    {
        var github = new Mock<IGitHubService>();
        StubBranchFile(github, OldServerDockerfile, MarkedDockerfile());
        var written = CaptureUpsert(github, out var path);

        var result = await EnsureWidenedApiAsync(github, OldServerDockerfile, [OldServerDockerfile]);

        Assert.NotNull(result);
        Assert.Null(result.RemovedDockerfilePath);
        Assert.Equal("Dockerfile", path.Value);
        github.Verify(g => g.CommitChangesAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<IReadOnlyList<(string, string)>>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task EnsureSsrWebsiteDockerfileAsync_BaseDirectoryMoved_DeletesDeployAtsOldDockerfileInTheSameCommit()
    {
        var github = NextApp();
        StubBranchFile(github, "Dockerfile", MarkedDockerfile("FROM node:20-alpine\n"));
        var commit = CaptureCommitChanges(github);

        var result = await Create(github).EnsureSsrWebsiteDockerfileAsync(
            "token", Owner, Repo, Branch, "apps/web", "next", [], null, null, null, "dist", CancellationToken.None,
            previousDockerfilePath: "Dockerfile");

        Assert.NotNull(result);
        Assert.Equal("move-commit", result.CommitSha);
        Assert.NotNull(commit.Value);
        var (message, files, deletions) = commit.Value!.Value;
        Assert.Equal("apps/web/Dockerfile", Assert.Single(files).Path);
        Assert.Equal(["Dockerfile"], deletions);
        Assert.StartsWith("Move Dockerfile for the website build from Dockerfile to apps/web/Dockerfile (generated by DeployAt)", message);
        Assert.Contains("Removed Dockerfile: DeployAt generated it, and the build now runs from apps/web.", message);
    }

    /// <summary>What the widened API's generator writes, so a test can stand it at the new path as current.</summary>
    private static async Task<string> GenerateWidenedOnceAsync()
    {
        var github = new Mock<IGitHubService>();
        var written = CaptureUpsert(github, out _);
        await EnsureWidenedApiAsync(github, previousDockerfilePath: null);
        Assert.NotNull(written.Value);
        return written.Value!;
    }

    // Plan item 3.33: a server's generated Dockerfile carries one build stage per worker of its unit,
    // regenerated every deploy. A worker then deploys as its own application from the same image with
    // `--target deployat-worker-<name>`; the default build is still the web app.

    private static readonly IReadOnlyList<DockerfileProcessStages.ProcessStage> Mailer =
        [new DockerfileProcessStages.ProcessStage("mailer", "dotnet My.Api.dll --mailer")];

    private static Task<ServerDockerfileResult?> EnsureApiWithWorkersAsync(
        Mock<IGitHubService> github, IReadOnlyList<DockerfileProcessStages.ProcessStage>? workers)
    {
        var (unit, snapshot) = Detected(SnapshotFixture.Repo($"{Owner}/{Repo}")
            .At(PinnedSha)
            .File("api/My.Api.csproj", WebCsproj)
            .Build(), "api");
        return Create(github).EnsureDockerfileForUnitAsync(
            "token", Owner, Repo, Branch, unit, snapshot, CancellationToken.None, workerStages: workers);
    }

    private static void ExistingApiDockerfile(Mock<IGitHubService> github, string content) =>
        github.Setup(g => g.GetFileMetadataAsync(
                It.IsAny<string>(), Owner, Repo, "api/Dockerfile", Branch, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubFileMetadata(content, "sha-1"));

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_WithAWorker_CommitsItsStage_AndTheMessageNamesIt()
    {
        var github = SingleProject();
        var written = CaptureUpsert(github, out _, out var message, out _);

        var result = await EnsureApiWithWorkersAsync(github, Mailer);

        Assert.NotNull(result);
        Assert.Equal(DockerfileProvisionOutcome.Created, result.Outcome);
        Assert.True(DockerfileProcessStages.HasStage(written.Value, "deployat-worker-mailer"));
        Assert.Contains("""CMD ["/bin/sh","-c","dotnet My.Api.dll --mailer"]""", written.Value);
        Assert.StartsWith(GeneratedDockerfile.Marker + "\n", written.Value);
        Assert.Contains("with build stage(s) deployat-worker-mailer for worker(s) mailer", message.Value);
        Assert.Equal(["deployat-worker-mailer"], result.WorkerStages);
        Assert.True(result.MissingWorkerStages is null or { Count: 0 });
    }

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_WithTheSameWorkerAgain_CommitsNothing()
    {
        var first = SingleProject();
        var written = CaptureUpsert(first, out _);
        await EnsureApiWithWorkersAsync(first, Mailer);

        var second = SingleProject();
        ExistingApiDockerfile(second, written.Value!);
        CaptureUpsert(second, out _);

        var result = await EnsureApiWithWorkersAsync(second, Mailer);

        Assert.NotNull(result);
        Assert.Equal(DockerfileProvisionOutcome.Unchanged, result.Outcome);
        Assert.Equal(["deployat-worker-mailer"], result.WorkerStages);
        second.Verify(g => g.UpsertFileAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_AWorkerRemoved_IsOneCommitWithoutTheSection()
    {
        var first = SingleProject();
        var withWorker = CaptureUpsert(first, out _);
        await EnsureApiWithWorkersAsync(first, Mailer);

        var second = SingleProject();
        ExistingApiDockerfile(second, withWorker.Value!);
        var written = CaptureUpsert(second, out _, out var message, out _);

        var result = await EnsureApiWithWorkersAsync(second, []);

        Assert.NotNull(result);
        Assert.Equal(DockerfileProvisionOutcome.Updated, result.Outcome);
        Assert.DoesNotContain(DockerfileProcessStages.SectionBegin, written.Value);
        Assert.False(DockerfileProcessStages.HasStage(written.Value, "deployat-worker-mailer"));
        Assert.Contains("without worker stages", message.Value);
        Assert.True(result.WorkerStages is null or { Count: 0 });
        second.Verify(g => g.UpsertFileAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_WithNoWorkers_WritesTheSameBytesAsBefore()
    {
        // An app with no workers -- every app before plan 3.33 -- must see no commit from this change.
        var before = SingleProject();
        var withoutParameter = await GenerateOnceAsync(before);

        var after = SingleProject();
        var written = CaptureUpsert(after, out _, out var message, out _);
        await EnsureApiWithWorkersAsync(after, []);

        Assert.Equal(withoutParameter, written.Value);
        Assert.DoesNotContain("worker", message.Value, StringComparison.OrdinalIgnoreCase);
    }

    private static (DeployableUnit Unit, RepositorySnapshot Snapshot) UsersOwnRootDockerfile(string? extraStages = null) =>
        Detected(SnapshotFixture.Repo($"{Owner}/{Repo}")
            .At(PinnedSha)
            .File("Dockerfile", """
                FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
                WORKDIR /src
                COPY . .
                RUN dotnet publish src/Mirqab.Api/Mirqab.Api.csproj -c Release -o /app

                FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS app
                WORKDIR /app
                COPY --from=build /app .
                EXPOSE 5000
                ENTRYPOINT ["dotnet", "Mirqab.Api.dll"]
                """ + (extraStages ?? string.Empty))
            .File("src/Mirqab.Api/Mirqab.Api.csproj", Web(@"..\Mirqab.Domain\Mirqab.Domain.csproj"))
            .File("src/Mirqab.Domain/Mirqab.Domain.csproj", Lib())
            .Build(), "src/Mirqab.Api");

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_AUsersOwnDockerfile_IsNotWritten_AndNamesTheMissingStage()
    {
        var github = new Mock<IGitHubService>();
        var (unit, snapshot) = UsersOwnRootDockerfile();
        Assert.Equal(Builder.UserDockerfile, unit.Build.Builder.Value);

        var result = await Create(github).EnsureDockerfileForUnitAsync(
            "token", Owner, Repo, Branch, unit, snapshot, CancellationToken.None, workerStages: Mailer);

        Assert.NotNull(result);
        Assert.Equal(DockerfileProvisionOutcome.UserOwned, result.Outcome);
        Assert.Equal(["deployat-worker-mailer"], result.MissingWorkerStages);
        Assert.True(result.WorkerStages is null or { Count: 0 });
        github.Verify(g => g.UpsertFileAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Never);
        github.Verify(g => g.CommitChangesAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<IReadOnlyList<(string, string)>>(), It.IsAny<IReadOnlyList<string>>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task EnsureDockerfileForUnitAsync_AUsersOwnDockerfileThatHasTheStage_ReportsItPresent()
    {
        // The stage as DeployAt's merged pull request leaves it: inside DeployAt's section.
        var github = new Mock<IGitHubService>();
        var (unit, snapshot) = UsersOwnRootDockerfile("""


            # DeployAt worker stages: begin
            FROM app AS deployat-worker-mailer
            CMD ["dotnet", "Mirqab.Api.dll", "--mailer"]

            FROM app
            # DeployAt worker stages: end
            """);

        var result = await Create(github).EnsureDockerfileForUnitAsync(
            "token", Owner, Repo, Branch, unit, snapshot, CancellationToken.None, workerStages: Mailer);

        Assert.NotNull(result);
        Assert.Equal(DockerfileProvisionOutcome.UserOwned, result.Outcome);
        Assert.Equal(["deployat-worker-mailer"], result.WorkerStages);
        Assert.True(result.MissingWorkerStages is null or { Count: 0 });
        Assert.True(result.CollidingWorkerStages is null or { Count: 0 });
    }

    /// <summary>
    /// Plan item 4.11 (D-D): a stage the user wrote by hand under the worker's name, outside DeployAt's
    /// section, is neither the worker's stage nor a missing one. It is theirs, the worker is skipped,
    /// and the notice says so.
    /// </summary>
    [Fact]
    public async Task EnsureDockerfileForUnitAsync_AUsersOwnStageOfTheWorkersName_Collides_NotPresentNorMissing()
    {
        var github = new Mock<IGitHubService>();
        var (unit, snapshot) = UsersOwnRootDockerfile("""


            FROM app AS deployat-worker-mailer
            CMD ["dotnet", "Mirqab.Api.dll", "--something-else"]

            FROM app
            """);

        var result = await Create(github).EnsureDockerfileForUnitAsync(
            "token", Owner, Repo, Branch, unit, snapshot, CancellationToken.None, workerStages: Mailer);

        Assert.NotNull(result);
        Assert.Equal(DockerfileProvisionOutcome.UserOwned, result.Outcome);
        Assert.Equal(["deployat-worker-mailer"], result.CollidingWorkerStages);
        Assert.True(result.WorkerStages is null or { Count: 0 });
        Assert.True(result.MissingWorkerStages is null or { Count: 0 });
        Assert.Contains("already has its own stage named 'deployat-worker-mailer'", result.Notice);
        Assert.Contains("'mailer'", result.Notice);
    }

    private sealed class CapturingLogger<T> : Microsoft.Extensions.Logging.ILogger<T>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel,
            Microsoft.Extensions.Logging.EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }

    /// <summary>Captures the content and path of the single file the provisioner writes.</summary>
    private static StrongBox<string?> CaptureUpsert(Mock<IGitHubService> github, out StrongBox<string?> path) =>
        CaptureUpsert(github, out path, out _, out _);

    /// <summary>Also captures the commit message and the blob sha the write was based on.</summary>
    private static StrongBox<string?> CaptureUpsert(
        Mock<IGitHubService> github,
        out StrongBox<string?> path,
        out StrongBox<string?> message,
        out StrongBox<string?> existingSha)
    {
        var content = new StrongBox<string?>(null);
        var capturedPath = new StrongBox<string?>(null);
        var capturedMessage = new StrongBox<string?>(null);
        var capturedSha = new StrongBox<string?>(null);
        path = capturedPath;
        message = capturedMessage;
        existingSha = capturedSha;

        github.Setup(g => g.UpsertFileAsync(
                It.IsAny<string>(), Owner, Repo, It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), Branch, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback((string _, string _, string _, string filePath, string fileContent,
                       string commitMessage, string _, string? sha, CancellationToken _) =>
            {
                capturedPath.Value = filePath;
                content.Value = fileContent;
                capturedMessage.Value = commitMessage;
                capturedSha.Value = sha;
            })
            .ReturnsAsync("sha");

        return content;
    }

    private static ServerDockerfileProvisioner Create(Mock<IGitHubService> github) =>
        new(github.Object, NullLogger<ServerDockerfileProvisioner>.Instance);

    private static GitHubContentItem Dir(string path) =>
        new(System.IO.Path.GetFileName(path), path, "dir");

    private static GitHubContentItem File(string path) =>
        new(System.IO.Path.GetFileName(path), path, "file");

    private static void StubDirectory(Mock<IGitHubService> github, string path, params GitHubContentItem[] items) =>
        github.Setup(g => g.ListAllContentsAsync(
                It.IsAny<string>(), Owner, Repo, path, Branch, It.IsAny<CancellationToken>()))
            .ReturnsAsync(items);

    private static void StubFileAt(Mock<IGitHubService> github, string path, string gitRef, string content) =>
        github.Setup(g => g.GetFileContentAsync(
                It.IsAny<string>(), Owner, Repo, path, gitRef, It.IsAny<CancellationToken>()))
            .ReturnsAsync(content);

    private static void StubFileAnyRef(Mock<IGitHubService> github, string path, string content) =>
        github.Setup(g => g.GetFileContentAsync(
                It.IsAny<string>(), Owner, Repo, path, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(content);

    private static void StubFile(Mock<IGitHubService> github, string path, string content) =>
        github.Setup(g => g.GetFileContentAsync(
                It.IsAny<string>(), Owner, Repo, path, Branch, It.IsAny<CancellationToken>()))
            .ReturnsAsync(content);

    /// <summary>Counts warnings so a test can assert the failure was reported, not just that it happened.</summary>
    private sealed class CountingLogger<T> : Microsoft.Extensions.Logging.ILogger<T>
    {
        public int Warnings { get; private set; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel,
            Microsoft.Extensions.Logging.EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == Microsoft.Extensions.Logging.LogLevel.Warning)
            {
                Warnings++;
            }
        }
    }
}
