using DeployAI.Infrastructure.GitHub;
using Moq;

namespace DeployAI.Tests.GitHub;

/// <summary>
/// Reading named files along a layout's search path. The layout is detection's answer to where the
/// app is; this only reads through it, nearest first.
/// </summary>
/// <remarks>
/// These were the read cases of the layout resolver's tests and of the env scan's layout tests (plan
/// item 1.45 deleted the resolving half). The incident they carry is the same: the env scan read only
/// <c>backend/src/appsettings.json</c>, found nothing because the file is at
/// <c>backend/src/YemenHub.Api</c>, and an API went to production crash-looping on "Jwt configuration
/// missing" — the wizard had shown no environment step at all.
/// </remarks>
public class RepositoryFileReaderTests
{
    private const string Owner = "tester";
    private const string Repo = "yemenConnect";
    private const string Branch = "main";
    private const string Api = "backend/src/YemenHub.Api";

    /// <summary>The layout detection binds for yemenConnect's API: its own folder, the build context, the root.</summary>
    private static readonly RepositoryLayout YemenHubApi = new(
        "backend/src", Api, Api + "/YemenHub.Api.csproj", [Api, "backend/src", ""], [Api]);

    [Fact]
    public async Task FindAsync_ReturnsTheNearestCopyAndSaysWhereItCameFrom()
    {
        // appsettings.json exists beside the app and nowhere else — the case the object-storage and env
        // scans missed entirely by reading only backend/src.
        var github = new Mock<IGitHubService>();
        StubFile(github, Api + "/appsettings.json", """{"Jwt":{"SigningKey":""},"Tickets":{"SigningKey":""}}""");

        var found = await Reader(github).FindAsync("t", Owner, Repo, Branch, YemenHubApi, "appsettings.json", CancellationToken.None);

        Assert.NotNull(found);
        Assert.Equal(Api + "/appsettings.json", found!.Path);
        // The keys whose absence caused two production incidents.
        Assert.Contains("Jwt", found.Content);
        Assert.Contains("Tickets", found.Content);
    }

    [Fact]
    public async Task FindAsync_PrefersTheAppsCopy_OverOneAtTheRoot()
    {
        // A file present both beside the app and at the repo root resolves to the app's copy — that is
        // the one the app actually reads.
        var github = new Mock<IGitHubService>();
        StubFile(github, "appsettings.json", """{"Root":true}""");
        StubFile(github, Api + "/appsettings.json", """{"App":true}""");

        var found = await Reader(github).FindAsync("t", Owner, Repo, Branch, YemenHubApi, "appsettings.json", CancellationToken.None);

        Assert.Equal(Api + "/appsettings.json", found!.Path);
    }

    [Fact]
    public async Task FindAsync_StillFindsRootLevelFiles_ForARepoThatKeepsThemThere()
    {
        // Nearest-first must not mean root-blind: most repos keep compose at the top, and the search
        // path ends there.
        var github = new Mock<IGitHubService>();
        StubFile(github, "docker-compose.yml", "services:\n  db:\n    image: postgres:16\n");

        var compose = await Reader(github).FindAsync("t", Owner, Repo, Branch, YemenHubApi, "docker-compose.yml", CancellationToken.None);

        Assert.NotNull(compose);
        Assert.Equal("docker-compose.yml", compose!.Path);
    }

    [Fact]
    public async Task FindAsync_ReadsNothing_ThroughAnUnreadLayout_BeyondTheDirectoryItNames()
    {
        var github = new Mock<IGitHubService>();
        var layout = RepositoryLayout.Unread("backend", "no unit in this test");

        var found = await Reader(github).FindAsync("t", Owner, Repo, Branch, layout, "appsettings.json", CancellationToken.None);

        Assert.Null(found);
        Assert.True(layout.IsInconclusive);
        github.Verify(g => g.GetFileContentAsync(
            It.IsAny<string>(), Owner, Repo, "backend/appsettings.json", Branch, It.IsAny<CancellationToken>()), Times.Once);
        github.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task FindAllBySuffixAsync_CollectsEveryManifestAlongThePath()
    {
        var github = new Mock<IGitHubService>();
        StubDir(github, Api, File(Api + "/YemenHub.Api.csproj"), File(Api + "/appsettings.json"));
        StubDir(github, "backend/src", Dir(Api), File("backend/src/Directory.Build.props"));
        StubFile(github, Api + "/YemenHub.Api.csproj", """<Project Sdk="Microsoft.NET.Sdk.Web"></Project>""");

        var csprojs = await Reader(github).FindAllBySuffixAsync(
            "t", Owner, Repo, Branch, YemenHubApi, ".csproj", CancellationToken.None);

        var only = Assert.Single(csprojs);
        Assert.Equal(Api + "/YemenHub.Api.csproj", only.Path);
    }

    [Fact]
    public async Task FindAllBySuffixAsync_SkipsADirectoryItCannotList_RatherThanFailing()
    {
        var github = new Mock<IGitHubService>();
        github.Setup(g => g.ListAllContentsAsync(It.IsAny<string>(), Owner, Repo, Api, Branch, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("API rate limit exceeded"));
        StubDir(github, "backend/src", File("backend/src/Shared.csproj"));
        StubFile(github, "backend/src/Shared.csproj", "<Project />");

        var csprojs = await Reader(github).FindAllBySuffixAsync(
            "t", Owner, Repo, Branch, YemenHubApi, ".csproj", CancellationToken.None);

        Assert.Equal("backend/src/Shared.csproj", Assert.Single(csprojs).Path);
    }

    private static RepositoryFileReader Reader(Mock<IGitHubService> github) => new(github.Object);

    private static GitHubContentItem Dir(string path) => new(Path.GetFileName(path), path, "dir");

    private static GitHubContentItem File(string path) => new(Path.GetFileName(path), path, "file");

    private static void StubDir(Mock<IGitHubService> github, string path, params GitHubContentItem[] items) =>
        github.Setup(g => g.ListAllContentsAsync(
                It.IsAny<string>(), Owner, Repo, path, Branch, It.IsAny<CancellationToken>()))
            .ReturnsAsync(items);

    private static void StubFile(Mock<IGitHubService> github, string path, string content) =>
        github.Setup(g => g.GetFileContentAsync(
                It.IsAny<string>(), Owner, Repo, path, Branch, It.IsAny<CancellationToken>()))
            .ReturnsAsync(content);
}
