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
    public async Task EnsureDockerfileAsync_FindsTheEntryProjectOneLevelDown()
    {
        // yemenConnect's shape, and the reason this method exists: backend/src holds four project
        // directories and no csproj of its own. ListAllContentsAsync reads one level despite its
        // name, so the search found nothing, returned null, and the Dockerfile was silently never
        // regenerated -- a fix to the generator could not reach the app it was written for.
        var github = new Mock<IGitHubService>();
        StubDirectory(github, "backend/src",
            Dir("backend/src/YemenHub.Api"),
            Dir("backend/src/YemenHub.Modules"),
            Dir("backend/src/YemenHub.Persistence"));

        StubDirectory(github, "backend/src/YemenHub.Api", File("backend/src/YemenHub.Api/YemenHub.Api.csproj"));
        StubDirectory(github, "backend/src/YemenHub.Modules", File("backend/src/YemenHub.Modules/YemenHub.Modules.csproj"));
        StubDirectory(github, "backend/src/YemenHub.Persistence", File("backend/src/YemenHub.Persistence/YemenHub.Persistence.csproj"));

        StubFile(github, "backend/src/YemenHub.Api/YemenHub.Api.csproj",
            """<Project Sdk="Microsoft.NET.Sdk.Web"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>""");
        StubFile(github, "backend/src/YemenHub.Modules/YemenHub.Modules.csproj",
            """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>""");
        StubFile(github, "backend/src/YemenHub.Persistence/YemenHub.Persistence.csproj",
            """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>""");

        string? written = null;
        github.Setup(g => g.UpsertFileAsync(
                It.IsAny<string>(), Owner, Repo, It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), Branch, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback((string _, string _, string _, string _, string content,
                       string _, string _, string? _, CancellationToken _) => written = content)
            .ReturnsAsync("sha");

        var result = await Create(github).EnsureDockerfileAsync(
            "token", Owner, Repo, Branch, "backend/src", "backend/src", CancellationToken.None);

        Assert.NotNull(result);
        Assert.NotNull(written);

        // The web project, not the first csproj it happened to see -- building YemenHub.Modules
        // would produce an image with no entry point.
        Assert.Contains("YemenHub.Api/YemenHub.Api.csproj", written);
        Assert.DoesNotContain("YemenHub.Modules.csproj", written);
    }

    [Fact]
    public async Task EnsureDockerfileAsync_ReturnsNullAndSaysSo_WhenThereIsNoEntryProject()
    {
        // A server that is not .NET at all. Returning null is correct -- but it used to be silent,
        // which is indistinguishable from "never ran" when you are reading logs to find out why a
        // generated file did not change.
        var github = new Mock<IGitHubService>();
        StubDirectory(github, "services/api", Dir("services/api/src"));
        StubDirectory(github, "services/api/src", File("services/api/src/index.ts"));

        var logger = new CountingLogger<ServerDockerfileProvisioner>();
        var provisioner = new ServerDockerfileProvisioner(
            github.Object, new RepositoryLayoutResolver(github.Object), new FrontendBuildDetector(), logger);

        var result = await provisioner.EnsureDockerfileAsync(
            "token", Owner, Repo, Branch, "services/api", "services/api", CancellationToken.None);

        Assert.Null(result);
        Assert.Equal(1, logger.Warnings);

        github.Verify(g => g.UpsertFileAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task EnsureDockerfileAsync_StillPrefersACsprojSittingDirectlyInTheServiceDirectory()
    {
        // The single-project shape, which already worked and must keep working: no descent needed.
        var github = new Mock<IGitHubService>();
        StubDirectory(github, "api", File("api/My.Api.csproj"));
        StubFile(github, "api/My.Api.csproj",
            """<Project Sdk="Microsoft.NET.Sdk.Web"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>""");

        string? written = null;
        github.Setup(g => g.UpsertFileAsync(
                It.IsAny<string>(), Owner, Repo, It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), Branch, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback((string _, string _, string _, string _, string content,
                       string _, string _, string? _, CancellationToken _) => written = content)
            .ReturnsAsync("sha");

        var result = await Create(github).EnsureDockerfileAsync(
            "token", Owner, Repo, Branch, "api", "api", CancellationToken.None);

        Assert.NotNull(result);
        Assert.Contains("My.Api.csproj", written);
    }

    [Fact]
    public async Task EnsureDockerfileAsync_WritesNothingWhenTheFileIsAlreadyWhatItWouldGenerate()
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

        var result = await Create(second).EnsureDockerfileAsync(
            "token", Owner, Repo, Branch, "api", "api", CancellationToken.None);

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
    public async Task EnsureDockerfileAsync_CommitsWhenTheGeneratedContentHasChanged()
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

        await Create(github).EnsureDockerfileAsync(
            "token", Owner, Repo, Branch, "api", "api", CancellationToken.None);

        Assert.NotNull(message);
        Assert.StartsWith("Update Dockerfile", message);
    }

    [Fact]
    public async Task EnsureDockerfileAsync_ComparesAgainstDecodedContent()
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
    public async Task EnsureDockerfileAsync_KeepsAUsersOwnDockerfileAndBuildsFromIt()
    {
        // The provisioner upserted whenever the content differed and never asked who wrote the file,
        // so a hand-written Dockerfile was replaced on the next deploy of the server and an
        // "Update Dockerfile ... (generated by DeployAt)" commit landed on the user's branch.
        var github = SingleProject();
        github.Setup(g => g.GetFileMetadataAsync(
                It.IsAny<string>(), Owner, Repo, "api/Dockerfile", Branch, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubFileMetadata(GeneratedDockerfileTests.UserDockerfile, "sha-user"));
        CaptureUpsert(github, out _);

        var result = await Create(github).EnsureDockerfileAsync(
            "token", Owner, Repo, Branch, "api", "api", CancellationToken.None);

        github.Verify(g => g.UpsertFileAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Never);

        // Not a null: the deploy still builds from a Dockerfile, the user's, at the same place, on
        // the port it declares -- and the user is told DeployAt left it alone.
        Assert.NotNull(result);
        Assert.Equal(DockerfileProvisionOutcome.UserOwned, result.Outcome);
        Assert.Equal("api", result.BaseDirectory);
        Assert.Equal("/Dockerfile", result.DockerfileLocation);
        Assert.Equal(5005, result.ExposedPort);
        Assert.Contains("Using your Dockerfile at api/Dockerfile; DeployAt did not change it", result.Notice);
    }

    [Fact]
    public async Task EnsureDockerfileAsync_AUsersOwnDockerfileDeclaresThePortItExposes()
    {
        // ExposedPort alone cannot say whether the port was read or guessed: with no EXPOSE it falls
        // back to the generator's 8080. A caller that must not overwrite a port it already has with a
        // guess needs to know which, so the port the file actually declares is carried on its own.
        var github = SingleProject();
        github.Setup(g => g.GetFileMetadataAsync(
                It.IsAny<string>(), Owner, Repo, "api/Dockerfile", Branch, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubFileMetadata(UserApiDockerfile("EXPOSE 5000"), "sha-user"));

        var result = await Create(github).EnsureDockerfileAsync(
            "token", Owner, Repo, Branch, "api", "api", CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(DockerfileProvisionOutcome.UserOwned, result.Outcome);
        Assert.Equal(5000, result.DeclaredPort);
        Assert.Equal(5000, result.ExposedPort);
    }

    [Fact]
    public async Task EnsureDockerfileAsync_AUsersOwnDockerfilesPortIsReadAtTheCommitTheDeployBuilds()
    {
        // DD-1. A user's Dockerfile is never written, so the deploy is not re-pinned and Coolify
        // builds the commit it was pinned to. Branch HEAD's EXPOSE can be one that commit does not
        // have: routing to it is a healthy container behind a 502. Whose file it is stays a question
        // about the branch, where any write would land.
        var github = SingleProject();
        github.Setup(g => g.GetFileMetadataAsync(
                It.IsAny<string>(), Owner, Repo, "api/Dockerfile", Branch, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubFileMetadata(UserApiDockerfile("EXPOSE 5000"), "sha-head"));
        github.Setup(g => g.GetFileMetadataAsync(
                It.IsAny<string>(), Owner, Repo, "api/Dockerfile", "abc123", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubFileMetadata(UserApiDockerfile("EXPOSE 4000"), "sha-pinned"));

        var result = await Create(github).EnsureDockerfileAsync(
            "token", Owner, Repo, Branch, "api", "api", CancellationToken.None, deployedCommitSha: "abc123");

        Assert.NotNull(result);
        Assert.Equal(DockerfileProvisionOutcome.UserOwned, result.Outcome);
        Assert.Equal(4000, result.DeclaredPort);
        Assert.Equal(4000, result.ExposedPort);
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
    public async Task EnsureDockerfileAsync_AUsersOwnDockerfileWithNoExposeDeclaresNoPort()
    {
        var github = SingleProject();
        github.Setup(g => g.GetFileMetadataAsync(
                It.IsAny<string>(), Owner, Repo, "api/Dockerfile", Branch, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubFileMetadata(UserApiDockerfile(string.Empty), "sha-user"));

        var result = await Create(github).EnsureDockerfileAsync(
            "token", Owner, Repo, Branch, "api", "api", CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(DockerfileProvisionOutcome.UserOwned, result.Outcome);
        Assert.Null(result.DeclaredPort);
    }

    [Fact]
    public async Task EnsureDockerfileAsync_DeployAtsOwnDockerfileDeclaresNoUserPort()
    {
        var github = SingleProject();
        CaptureUpsert(github, out _);

        var result = await Create(github).EnsureDockerfileAsync(
            "token", Owner, Repo, Branch, "api", "api", CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(DockerfileProvisionOutcome.Created, result.Outcome);
        Assert.Null(result.DeclaredPort);
    }

    private static string UserApiDockerfile(string exposeLine) => $"""
        FROM mcr.microsoft.com/dotnet/aspnet:8.0
        WORKDIR /app
        COPY publish/ .
        {exposeLine}
        ENTRYPOINT ["dotnet", "My.Api.dll"]
        """;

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

    [Fact]
    public async Task EnsureDockerfileAsync_RegeneratesAFileThatCarriesTheMarker()
    {
        var github = SingleProject();
        github.Setup(g => g.GetFileMetadataAsync(
                It.IsAny<string>(), Owner, Repo, "api/Dockerfile", Branch, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubFileMetadata(GeneratedDockerfile.Marker + "\nFROM scratch\n", "sha-1"));
        var written = CaptureUpsert(github, out _, out var message, out var sha);

        var result = await Create(github).EnsureDockerfileAsync(
            "token", Owner, Repo, Branch, "api", "api", CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(DockerfileProvisionOutcome.Updated, result.Outcome);
        Assert.Null(result.Notice);
        Assert.StartsWith(GeneratedDockerfile.Marker + "\n", written.Value);
        Assert.Contains("dotnet publish My.Api.csproj", written.Value);
        Assert.StartsWith("Update Dockerfile", message.Value);
        Assert.Equal("sha-1", sha.Value);
    }

    [Fact]
    public async Task EnsureDockerfileAsync_CreatesAMarkedFileWhenThereIsNone()
    {
        var github = SingleProject();
        var written = CaptureUpsert(github, out var path, out var message, out _);

        var result = await Create(github).EnsureDockerfileAsync(
            "token", Owner, Repo, Branch, "api", "api", CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(DockerfileProvisionOutcome.Created, result.Outcome);
        Assert.Equal("api/Dockerfile", path.Value);
        Assert.StartsWith(GeneratedDockerfile.Marker + "\n", written.Value);
        Assert.StartsWith("Add Dockerfile", message.Value);
    }

    [Fact]
    public async Task EnsureDockerfileAsync_ReturnsTheCommitThatWroteTheFile()
    {
        // A Coolify deploy is pinned to one commit. The Dockerfile is written after that commit was
        // chosen, so the deploy has to learn which commit holds it, or it builds the one before.
        var github = SingleProject();
        CaptureUpsert(github, out _);

        var result = await Create(github).EnsureDockerfileAsync(
            "token", Owner, Repo, Branch, "api", "api", CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("sha", result.CommitSha);
    }

    [Fact]
    public async Task EnsureDockerfileAsync_RegeneratesAndMarksTheOldGeneratorsUnmarkedOutput()
    {
        // Every app deployed before the marker existed has DeployAt's Dockerfile without it. Treating
        // those as the user's would freeze them at whatever the generator wrote that day -- the
        // created-once failure this regeneration was added to end.
        var github = SingleProject();
        github.Setup(g => g.GetFileMetadataAsync(
                It.IsAny<string>(), Owner, Repo, "api/Dockerfile", Branch, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubFileMetadata(GeneratedDockerfileTests.LegacyDotnetDockerfile, "sha-1"));
        var written = CaptureUpsert(github, out _, out var message, out _);

        var result = await Create(github).EnsureDockerfileAsync(
            "token", Owner, Repo, Branch, "api", "api", CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(DockerfileProvisionOutcome.Updated, result.Outcome);
        Assert.StartsWith(GeneratedDockerfile.Marker + "\n", written.Value);
        // The commit names what changed: this one also hands the file a marker it never had.
        Assert.Contains("mark", message.Value, StringComparison.OrdinalIgnoreCase);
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
    public async Task EnsureDockerfileAsync_TheUpdateCommitNamesTheInstructionsThatChanged()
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

        await Create(github).EnsureDockerfileAsync(
            "token", Owner, Repo, Branch, "api", "api", CancellationToken.None);

        Assert.StartsWith("Update Dockerfile for Coolify deployment (generated by DeployAt)", message.Value);
        Assert.Contains("+ && apt-get install -y --no-install-recommends libgssapi-krb5-2 curl \\", message.Value);
        Assert.Contains("- && apt-get install -y --no-install-recommends libgssapi-krb5-2 \\", message.Value);
        // Comments are explanation, not instructions; they are not listed as changes.
        Assert.DoesNotContain("+ # curl is for", message.Value);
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
    public async Task EnsureDockerfileAsync_ReportsTheGeneratedHealthEndpoint_WhenTheRepositoryHasIt()
    {
        // Read at the commit that wrote the Dockerfile ("sha" here): the deploy is pinned to it, so
        // it is the source the image is built from.
        var github = SingleProject();
        StubFileAt(github, "api/Controllers/HealthController.cs", "sha", GeneratedHealthController);
        CaptureUpsert(github, out _);

        var result = await Create(github).EnsureDockerfileAsync(
            "token", Owner, Repo, Branch, "api", "api", CancellationToken.None, deployedCommitSha: "trigger-sha");

        Assert.NotNull(result);
        Assert.Equal("/api/v1/health", result.HealthCheckPath);
        Assert.Equal(HealthEndpointStatus.Found, result.HealthEndpoint);
    }

    [Fact]
    public async Task EnsureDockerfileAsync_FindsTheHealthEndpointBesideTheEntryProjectOfAModularMonolith()
    {
        // The setup PR writes Controllers/ beside the web project, which in a modular monolith is
        // one level below the build root the target is configured at.
        var github = new Mock<IGitHubService>();
        StubDirectory(github, "backend", Dir("backend/Shop.Api"), Dir("backend/Shop.Domain"));
        StubDirectory(github, "backend/Shop.Api", File("backend/Shop.Api/Shop.Api.csproj"));
        StubDirectory(github, "backend/Shop.Domain", File("backend/Shop.Domain/Shop.Domain.csproj"));
        StubFile(github, "backend/Shop.Api/Shop.Api.csproj", WebCsproj);
        StubFile(github, "backend/Shop.Domain/Shop.Domain.csproj",
            """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>""");
        StubFileAt(github, "backend/Shop.Api/Controllers/HealthController.cs", "sha", GeneratedHealthController);
        CaptureUpsert(github, out _);

        var result = await Create(github).EnsureDockerfileAsync(
            "token", Owner, Repo, Branch, "backend", "backend", CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("/api/v1/health", result.HealthCheckPath);
    }

    [Fact]
    public async Task EnsureDockerfileAsync_KnowsNoHealthPath_WhenTheRepositoryHasNoHealthEndpoint()
    {
        var github = SingleProject();
        CaptureUpsert(github, out _);

        var result = await Create(github).EnsureDockerfileAsync(
            "token", Owner, Repo, Branch, "api", "api", CancellationToken.None);

        Assert.NotNull(result);
        Assert.Null(result.HealthCheckPath);
        Assert.Equal(HealthEndpointStatus.Absent, result.HealthEndpoint);
    }

    [Fact]
    public async Task EnsureDockerfileAsync_KnowsNoHealthPath_WhenTheHealthControllerRequiresSignIn()
    {
        // Coolify passes 2xx and 3xx only. A 401 from the check is a deploy that never goes live.
        var github = SingleProject();
        StubFileAt(github, "api/Controllers/HealthController.cs", "sha",
            GeneratedHealthController.Replace("[ApiController]", "[ApiController]\n[Authorize]"));
        CaptureUpsert(github, out _);

        var result = await Create(github).EnsureDockerfileAsync(
            "token", Owner, Repo, Branch, "api", "api", CancellationToken.None);

        Assert.NotNull(result);
        Assert.Null(result.HealthCheckPath);
        // The controller is there: "absent" would tell the user to add a file they already have.
        Assert.Equal(HealthEndpointStatus.NotServedToTheCheck, result.HealthEndpoint);
        Assert.Contains("sign-in", result.HealthEndpointDetail);
    }

    [Fact]
    public async Task EnsureDockerfileAsync_DoesNotGateOnAHealthControllerAtTheBuildRootOutsideTheEntryProject()
    {
        // A modular monolith keeps only the .sln at the build root; an SDK-style csproj one level
        // down does not compile a controller sitting there, so the route would answer 404 and every
        // release would fail its check with the old version still serving.
        var github = new Mock<IGitHubService>();
        StubDirectory(github, "backend", Dir("backend/Shop.Api"), Dir("backend/Shop.Domain"));
        StubDirectory(github, "backend/Shop.Api", File("backend/Shop.Api/Shop.Api.csproj"));
        StubDirectory(github, "backend/Shop.Domain", File("backend/Shop.Domain/Shop.Domain.csproj"));
        StubFile(github, "backend/Shop.Api/Shop.Api.csproj", WebCsproj);
        StubFile(github, "backend/Shop.Domain/Shop.Domain.csproj",
            """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>""");
        StubFileAnyRef(github, "backend/Controllers/HealthController.cs", GeneratedHealthController);
        CaptureUpsert(github, out _);

        var result = await Create(github).EnsureDockerfileAsync(
            "token", Owner, Repo, Branch, "backend", "backend", CancellationToken.None);

        Assert.NotNull(result);
        Assert.Null(result.HealthCheckPath);
    }

    [Fact]
    public async Task EnsureDockerfileAsync_ReadsTheHealthEndpointAtTheCommitTheDeployBuilds()
    {
        // The deploy is pinned to the commit chosen at trigger time. Branch HEAD can be ahead of it:
        // gating on an endpoint that arrived after the pinned commit fails a release on a 404.
        var dockerfile = await GenerateOnceAsync(SingleProject());

        var github = SingleProject();
        github.Setup(g => g.GetFileMetadataAsync(
                It.IsAny<string>(), Owner, Repo, "api/Dockerfile", Branch, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubFileMetadata(dockerfile, "sha-1"));
        StubFile(github, "api/Controllers/HealthController.cs", GeneratedHealthController);

        var atHeadOnly = await Create(github).EnsureDockerfileAsync(
            "token", Owner, Repo, Branch, "api", "api", CancellationToken.None, deployedCommitSha: "trigger-sha");

        Assert.NotNull(atHeadOnly);
        Assert.Equal(DockerfileProvisionOutcome.Unchanged, atHeadOnly.Outcome);
        Assert.Null(atHeadOnly.HealthCheckPath);

        StubFileAt(github, "api/Controllers/HealthController.cs", "trigger-sha", GeneratedHealthController);

        var atThePinnedCommit = await Create(github).EnsureDockerfileAsync(
            "token", Owner, Repo, Branch, "api", "api", CancellationToken.None, deployedCommitSha: "trigger-sha");

        Assert.Equal("/api/v1/health", atThePinnedCommit?.HealthCheckPath);
    }

    [Fact]
    public async Task EnsureDockerfileAsync_DoesNotGate_WhenTheRouteIsOnlyMentionedInAComment()
    {
        var github = SingleProject();
        StubFileAt(github, "api/Controllers/HealthController.cs", "sha",
            GeneratedHealthController
                .Replace("[Route(\"api/v1/health\")]", "// Was [Route(\"api/v1/health\")]\n[Route(\"api/v1/healthz\")]"));
        CaptureUpsert(github, out _);

        var result = await Create(github).EnsureDockerfileAsync(
            "token", Owner, Repo, Branch, "api", "api", CancellationToken.None);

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
    public async Task EnsureDockerfileAsync_DoesNotGate_WhenTheAppWouldRefuseTheCheck(
        string file, string content, string named)
    {
        // Each of these turns the check's anonymous GET to 127.0.0.1 into a 401 or a 400, outside the
        // controller file: every release of the app would fail its check.
        var github = SingleProject();
        StubFileAt(github, "api/Controllers/HealthController.cs", "sha", GeneratedHealthController);
        StubFileAt(github, file, "sha", content);
        CaptureUpsert(github, out _);

        var result = await Create(github).EnsureDockerfileAsync(
            "token", Owner, Repo, Branch, "api", "api", CancellationToken.None);

        Assert.NotNull(result);
        Assert.Null(result.HealthCheckPath);
        Assert.Equal(HealthEndpointStatus.NotServedToTheCheck, result.HealthEndpoint);
        Assert.Contains(named, result.HealthEndpointDetail);
    }

    [Theory]
    [InlineData("api/Program.cs", "app.MapControllers();")]
    [InlineData("api/appsettings.json", """{ "AllowedHosts": "*" }""")]
    [InlineData("api/appsettings.json", "{ // comments are allowed here\n  \"AllowedHosts\": \"shop.example.com;127.0.0.1\", }")]
    public async Task EnsureDockerfileAsync_StillGates_WhenTheAppAdmitsTheCheck(string file, string content)
    {
        var github = SingleProject();
        StubFileAt(github, "api/Controllers/HealthController.cs", "sha", GeneratedHealthController);
        StubFileAt(github, file, "sha", content);
        CaptureUpsert(github, out _);

        var result = await Create(github).EnsureDockerfileAsync(
            "token", Owner, Repo, Branch, "api", "api", CancellationToken.None);

        Assert.Equal("/api/v1/health", result?.HealthCheckPath);
    }

    [Fact]
    public async Task EnsureDockerfileAsync_AnAllowAnonymousControllerIsReachableDespiteAFallbackPolicy()
    {
        var github = SingleProject();
        StubFileAt(github, "api/Controllers/HealthController.cs", "sha",
            GeneratedHealthController.Replace("[ApiController]", "[ApiController]\n[AllowAnonymous]"));
        StubFileAt(github, "api/Program.cs", "sha",
            "builder.Services.AddAuthorization(o => o.FallbackPolicy = policy);");
        CaptureUpsert(github, out _);

        var result = await Create(github).EnsureDockerfileAsync(
            "token", Owner, Repo, Branch, "api", "api", CancellationToken.None);

        Assert.Equal("/api/v1/health", result?.HealthCheckPath);
    }

    [Fact]
    public async Task EnsureDockerfileAsync_KnowsNoHealthPath_ForAUsersOwnDockerfile()
    {
        // The endpoint exists, but DeployAt did not build the image: it cannot know the image has
        // curl or wget, and without either Coolify fails every deploy.
        var github = SingleProject();
        StubFile(github, "api/Controllers/HealthController.cs", GeneratedHealthController);
        github.Setup(g => g.GetFileMetadataAsync(
                It.IsAny<string>(), Owner, Repo, "api/Dockerfile", Branch, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubFileMetadata(GeneratedDockerfileTests.UserDockerfile, "sha-user"));

        var result = await Create(github).EnsureDockerfileAsync(
            "token", Owner, Repo, Branch, "api", "api", CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(DockerfileProvisionOutcome.UserOwned, result.Outcome);
        Assert.Null(result.HealthCheckPath);
    }

    [Fact]
    public async Task EnsureDockerfileAsync_StillReturnsTheBuild_WhenTheHealthEndpointCannotBeRead()
    {
        // Advisory on top of advisory: the Dockerfile was already committed, and losing that result
        // (and the commit the deploy must be pinned to) over a failed read of one more file would
        // be the worse outcome. It costs only the gate.
        var github = SingleProject();
        github.Setup(g => g.GetFileContentAsync(
                It.IsAny<string>(), Owner, Repo, "api/Controllers/HealthController.cs", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("GitHub is having a moment"));
        CaptureUpsert(github, out _);

        var result = await Create(github).EnsureDockerfileAsync(
            "token", Owner, Repo, Branch, "api", "api", CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("sha", result.CommitSha);
        Assert.Null(result.HealthCheckPath);
        // Could not look, which is not the same as found nothing: the user must not be told the
        // endpoint is missing from a repository that may well have it.
        Assert.Equal(HealthEndpointStatus.Unreadable, result.HealthEndpoint);
    }

    [Fact]
    public async Task EnsureDockerfileAsync_ReportsUnreadable_WhenTheAppsSettingsCannotBeRead()
    {
        var github = SingleProject();
        StubFileAt(github, "api/Controllers/HealthController.cs", "sha", GeneratedHealthController);
        github.Setup(g => g.GetFileContentAsync(
                It.IsAny<string>(), Owner, Repo, "api/Program.cs", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("rate limited"));
        CaptureUpsert(github, out _);

        var result = await Create(github).EnsureDockerfileAsync(
            "token", Owner, Repo, Branch, "api", "api", CancellationToken.None);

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

    /// <summary>Runs the generator once against an empty repository and returns what it wrote.</summary>
    private static async Task<string> GenerateOnceAsync(Mock<IGitHubService> github)
    {
        var written = CaptureUpsert(github, out _);
        await Create(github).EnsureDockerfileAsync(
            "token", Owner, Repo, Branch, "api", "api", CancellationToken.None);
        Assert.NotNull(written.Value);
        return written.Value!;
    }

    [Fact]
    public async Task EnsureSsrWebsiteDockerfileAsync_FindsTheFrontendOneLevelDown()
    {
        // The website half of the same gap. This read only the configured directory, so a target
        // pointed at "apps" with the Next.js app in "apps/web" found no package.json, returned null,
        // and the site stayed on Nixpacks -- which bakes the source's localhost API URL into the
        // bundle. The generated Dockerfile exists to stop exactly that, and could not reach it.
        var github = new Mock<IGitHubService>();
        StubDirectory(github, "apps", Dir("apps/web"));
        StubDirectory(github, "apps/web", File("apps/web/package.json"));
        StubFile(github, "apps/web/package.json",
            """{ "name": "web", "dependencies": { "next": "15.0.0" }, "scripts": { "build": "next build" } }""");

        var written = CaptureUpsert(github, out var path);

        var result = await Create(github).EnsureSsrWebsiteDockerfileAsync(
            "token", Owner, Repo, Branch, "apps", "next", ["NEXT_PUBLIC_API_URL"],
            null, null, null, "dist", CancellationToken.None);

        Assert.NotNull(result);

        // The build context has to be the directory the package.json is in, or the image installs
        // from a directory with no manifest.
        Assert.Equal("apps/web", result.BaseDirectory);
        Assert.Equal("apps/web/Dockerfile", path.Value);
        Assert.Contains("NEXT_PUBLIC_API_URL", written.Value);
    }

    [Fact]
    public async Task EnsureSsrWebsiteDockerfileAsync_RefusesToBuildADifferentAppFoundNearby()
    {
        // Descending without evidence is worse than not descending. A website target pointed at a
        // directory holding both halves would otherwise take whichever manifest was listed first --
        // here the API's -- and build the backend as the website.
        var github = new Mock<IGitHubService>();
        StubDirectory(github, "", Dir("server"), Dir("client"));
        StubDirectory(github, "server", File("server/package.json"));
        StubFile(github, "server/package.json",
            """{ "name": "api", "dependencies": { "express": "4.19.0" } }""");

        var result = await Create(github).EnsureSsrWebsiteDockerfileAsync(
            "token", Owner, Repo, Branch, string.Empty, "next", [], null, null, null, "dist", CancellationToken.None);

        Assert.Null(result);
        github.Verify(g => g.UpsertFileAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Never);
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

    [Fact]
    public async Task EnsureSsrWebsiteDockerfileAsync_SaysItCouldNotRead_RatherThanNothingToDo()
    {
        // Leaving a site on Nixpacks because the repository could not be read is a different fact
        // from leaving it there because the app is not Node, and they used to log identically.
        var github = new Mock<IGitHubService>();
        var logger = new CountingLogger<ServerDockerfileProvisioner>();
        var provisioner = new ServerDockerfileProvisioner(
            github.Object, new RepositoryLayoutResolver(github.Object), new FrontendBuildDetector(), logger);

        var result = await provisioner.EnsureSsrWebsiteDockerfileAsync(
            "token", Owner, Repo, Branch, "apps/web", "next", [], null, null, null, "dist", CancellationToken.None);

        Assert.Null(result);
        Assert.Equal(1, logger.Warnings);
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
    public async Task EnsureDockerfileAsync_D7_TheLegacyPathBuildsTheConfiguredFolder_WhichCannotSeeShared()
    {
        // Why 1.16 exists, pinned: the same repository through the configured folders writes the
        // Dockerfile inside src/Api, so `COPY . .` never brings shared/Lib into the build.
        var github = new Mock<IGitHubService>();
        var written = CaptureUpsert(github, out var path);
        StubDirectory(github, "src/Api", File("src/Api/Api.csproj"));
        StubFile(github, "src/Api/Api.csproj", Web(@"..\..\shared\Lib\Lib.csproj"));

        var result = await Create(github).EnsureDockerfileAsync(
            "token", Owner, Repo, Branch, "src/Api", "src/Api", CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("src/Api", result.BaseDirectory);
        Assert.Equal("src/Api/Dockerfile", path.Value);
        Assert.Contains("RUN dotnet publish Api.csproj ", written.Value);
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
        var provisioner = new ServerDockerfileProvisioner(
            github.Object, new RepositoryLayoutResolver(github.Object), new FrontendBuildDetector(), logger);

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

    /// <summary>The real resolver over the same mocked GitHub service: these tests exist to prove the
    /// monorepo descent picks the web project, so stubbing it would remove what they check.</summary>
    private static ServerDockerfileProvisioner Create(Mock<IGitHubService> github) =>
        new(github.Object,
            new RepositoryLayoutResolver(github.Object),
            new FrontendBuildDetector(),
            NullLogger<ServerDockerfileProvisioner>.Instance);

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
