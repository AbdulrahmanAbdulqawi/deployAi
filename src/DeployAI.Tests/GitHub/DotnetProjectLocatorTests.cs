using DeployAI.Infrastructure.GitHub;
using Moq;

namespace DeployAI.Tests.GitHub;

/// <summary>
/// Which project is the app, for a directory that may hold only a solution.
///
/// A multi-project .NET solution puts the API in one directory and the projects it references in
/// siblings, so the deployment is rooted at the directory holding them all — and that directory
/// has a <c>.sln</c> and no <c>.csproj</c>. Every lookup that reads the build root finds nothing
/// there: TicketHub's API got no generated Dockerfile, its database requirement read as "none",
/// and its environment scan reported that an app needing a connection string, a JWT key and two
/// storage credentials needs no configuration at all.
/// </summary>
public class DotnetProjectLocatorTests
{
    private const string Token = "token";
    private const string Owner = "owner";
    private const string Repo = "TicketHub";
    private const string Branch = "master";

    private readonly Mock<IGitHubService> _gitHub = new();

    private const string Solution = """
        Microsoft Visual Studio Solution File, Format Version 12.00
        Project("{9A19103F-16F7-4668-BE54-9A1E7A4F7556}") = "TicketHub.Data", "TicketHub.Data\TicketHub.Data.csproj", "{A1}"
        EndProject
        Project("{9A19103F-16F7-4668-BE54-9A1E7A4F7556}") = "TicketHub.Server", "TicketHub.Server\TicketHub.Server.csproj", "{A2}"
        EndProject
        """;

    private DotnetProjectLocator Locator() => new(_gitHub.Object);

    private void StubFiles(string directory, params string[] names) =>
        _gitHub.Setup(g => g.ListAllContentsAsync(Token, Owner, Repo, directory, Branch, It.IsAny<CancellationToken>()))
            .ReturnsAsync(names
                .Select(name => new GitHubContentItem(
                    name, string.IsNullOrEmpty(directory) ? name : $"{directory}/{name}", "file"))
                .ToList());

    private void StubFile(string path, string content) =>
        _gitHub.Setup(g => g.GetFileContentAsync(Token, Owner, Repo, path, Branch, It.IsAny<CancellationToken>()))
            .ReturnsAsync(content);

    private void SetupSolutionRoot()
    {
        StubFiles(string.Empty, "TicketHub.sln", "NuGet.config");
        StubFile("TicketHub.sln", Solution);
        StubFile("TicketHub.Data/TicketHub.Data.csproj", """<Project Sdk="Microsoft.NET.Sdk" />""");
        StubFile("TicketHub.Server/TicketHub.Server.csproj", """<Project Sdk="Microsoft.NET.Sdk.Web" />""");
    }

    [Fact]
    public async Task LocateAsync_FindsTheAppProjectThroughTheSolution()
    {
        SetupSolutionRoot();

        var project = await Locator().LocateAsync(Token, Owner, Repo, Branch, string.Empty, CancellationToken.None);

        Assert.Equal("TicketHub.Server/TicketHub.Server.csproj", project!.Path);
        Assert.Equal("TicketHub.Server", project.Directory);
    }

    /// <summary>
    /// A project sitting in the directory itself is the ordinary case, and answering only the
    /// solution case made this method's name a lie for it.
    /// </summary>
    [Fact]
    public async Task LocateAsync_FindsAProjectInTheDirectoryItself()
    {
        StubFiles("server", "Breeze.Api.csproj", "appsettings.json");
        StubFile("server/Breeze.Api.csproj", """<Project Sdk="Microsoft.NET.Sdk.Web" />""");

        var project = await Locator().LocateAsync(Token, Owner, Repo, Branch, "server", CancellationToken.None);

        Assert.Equal("Breeze.Api.csproj", project!.Path);
        Assert.Equal(string.Empty, project.Directory);
    }

    /// <summary>
    /// A solution of libraries has no entry point. Picking one anyway produces an image that
    /// starts nothing, which is the failure the SDK check exists to prevent.
    /// </summary>
    [Fact]
    public async Task LocateAsync_ClaimsNothing_WhenNoProjectIsRunnable()
    {
        StubFiles(string.Empty, "TicketHub.sln");
        StubFile("TicketHub.sln", Solution);
        StubFile("TicketHub.Data/TicketHub.Data.csproj", """<Project Sdk="Microsoft.NET.Sdk" />""");
        StubFile("TicketHub.Server/TicketHub.Server.csproj", """<Project Sdk="Microsoft.NET.Sdk" />""");

        Assert.Null(await Locator().LocateAsync(Token, Owner, Repo, Branch, string.Empty, CancellationToken.None));
    }

    /// <summary>
    /// The configuration an env scan has to read. Reading it at the build root — where the scan
    /// looked — returns nothing, and nothing was reported as "this app needs no configuration".
    /// </summary>
    [Fact]
    public async Task ReadProjectFileAsync_ReadsConfigurationBesideTheProject_NotAtTheBuildRoot()
    {
        SetupSolutionRoot();
        StubFile("TicketHub.Server/appsettings.json", """
            { "ConnectionStrings": { "DefaultConnection": "" }, "Jwt": { "Key": "" } }
            """);

        var content = await Locator().ReadProjectFileAsync(
            Token, Owner, Repo, Branch, string.Empty, "appsettings.json", CancellationToken.None);

        Assert.Contains("Jwt", content);
        Assert.Contains("DefaultConnection", content);
    }

    /// <summary>
    /// A project already at the directory searched needs no second read — the caller's own lookup
    /// covers it, and returning it here would fetch the same file twice on every scan.
    /// </summary>
    [Fact]
    public async Task ReadProjectFileAsync_ReadsNothing_WhenTheProjectIsTheDirectoryItself()
    {
        StubFiles("server", "Breeze.Api.csproj");
        StubFile("server/Breeze.Api.csproj", """<Project Sdk="Microsoft.NET.Sdk.Web" />""");

        var content = await Locator().ReadProjectFileAsync(
            Token, Owner, Repo, Branch, "server", "appsettings.json", CancellationToken.None);

        Assert.Null(content);
    }
}
