using System.IO.Compression;
using DeployAI.Api.Services;
using DeployAI.Api.Services.DeploymentTemplates;
using DeployAI.Core.Deployments;
using DeployAI.Core.Detection;
using DeployAI.Data;
using DeployAI.Infrastructure.GitHub;
using DeployAI.Infrastructure.Options;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace DeployAI.Tests.Services;

/// <summary>
/// The bound unit has to survive every hop from the fix service to the sandbox: the generator, the
/// workspace service, the session's constructor and its re-resolve before each verification build.
/// Every hop is an optional parameter, so dropping the unit at any one of them still compiles and
/// quietly brings D20 back — a Node server's fix verified with <c>dotnet build</c>. These pin the wiring
/// (review of plan item 1.28).
/// </summary>
public sealed class FixBuildUnitThreadingTests
{
    private static readonly DeployTargetConfig ServerConfig = DeployTargetConfig.Parse("""{"role":"server","rootDirectory":"api"}""");

    private static readonly DeploymentFailureAnalysis Analysis =
        new(DeploymentFailureCategory.CodeBuild, "build failed", null, ["api/src/index.ts"], true);

    private static DeployableUnit NodeServer() =>
        DetectionUnitBindingTests.Deployable("api", UnitRole.Server) with { ManifestPath = "api/package.json" };

    [Fact]
    public async Task TheGenerator_HandsTheUnitToTheBuildWorkspace()
    {
        var unit = NodeServer();
        DeployableUnit? received = null;
        var workspace = new Mock<IFixBuildWorkspaceService>(MockBehavior.Strict);
        workspace
            .Setup(w => w.CreateSessionAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<DeployTargetConfig>(), It.IsAny<string?>(), It.IsAny<DeploymentFailureAnalysis>(),
                It.IsAny<CancellationToken>(), It.IsAny<DeployableUnit?>()))
            .Callback((string _, string _, string _, string _, string _, DeployTargetConfig _, string? _,
                DeploymentFailureAnalysis _, CancellationToken _, DeployableUnit? u) => received = u)
            .ThrowsAsync(new SessionCaptured());

        await using var db = new DeployAIDbContext(new DbContextOptionsBuilder<DeployAIDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var generator = new ClaudeDeploymentFixGenerator(
            new AnthropicMessageClient(new HttpClient(), Microsoft.Extensions.Options.Options.Create(new AnthropicOptions { ApiKey = "test-key" })),
            Mock.Of<IGitHubService>(MockBehavior.Strict),
            workspace.Object,
            new DeploymentTemplateResolver(new DeploymentTemplateCatalog()),
            Microsoft.Extensions.Options.Options.Create(new FixBuildOptions()),
            db,
            Microsoft.Extensions.Options.Options.Create(new AnthropicOptions { ApiKey = "test-key" }));

        await Assert.ThrowsAsync<SessionCaptured>(() => generator.GenerateFixFilesAsync(
            Guid.NewGuid(), "owner", "repo", "abc123", "token", "coolify", "express",
            ServerConfig, Analysis, null, CancellationToken.None, unit: unit));

        Assert.Same(unit, received);
    }

    [Fact]
    public async Task TheWorkspace_BuildsTheSessionsVerificationPlan_AndEveryRebuild_FromTheUnit()
    {
        var gitHub = new Mock<IGitHubService>();
        gitHub.Setup(g => g.DownloadRepositoryZipballAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => Zipball(("repo-abc123/api/package.json", """{"name":"api","scripts":{"build":"tsc"}}""")));
        var runner = new CapturingRunner();
        var service = new FixBuildWorkspaceService(
            gitHub.Object,
            runner,
            Microsoft.Extensions.Options.Options.Create(new FixBuildOptions { AllowAgentBuildCommands = true, VerifyOnSubmitLocally = true }));

        await using (var session = await service.CreateSessionAsync(
            "token", "owner", "repo", "abc123", "coolify", ServerConfig, "express", Analysis, CancellationToken.None, NodeServer()))
        {
            Assert.Equal(new FixBuildPlan("api", "npm ci", "npm run build"), session.VerificationPlan);
        }

        await service.RunBuildAsync(
            "token", "owner", "repo", "abc123", "coolify", ServerConfig, "express", Analysis, [], CancellationToken.None, NodeServer());

        Assert.Equal(["npm ci", "npm run build"], runner.Commands);
        Assert.All(runner.WorkingDirectories, dir => Assert.EndsWith(Path.Combine("repo-abc123", "api"), dir));
    }

    /// <summary>
    /// Plan item 1.39 through the real workspace: with no detected unit and no configured build command
    /// the sandbox used to guess — <c>dotnet build</c> for any server, a Node one included (D20) — and
    /// reject every fix on the guess's failure. Now no build runs, the agent is handed no build command,
    /// and the result says in words that the fix was not verified by a build.
    /// </summary>
    [Fact]
    public async Task TheWorkspace_WithNoUnitAndNoConfiguredBuild_RunsNoBuild_AndSaysTheFixWasNotVerified()
    {
        var gitHub = new Mock<IGitHubService>();
        gitHub.Setup(g => g.DownloadRepositoryZipballAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => Zipball(("repo-abc123/api/package.json", """{"name":"api","scripts":{"build":"tsc"}}""")));
        var runner = new CapturingRunner();
        var service = new FixBuildWorkspaceService(
            gitHub.Object,
            runner,
            Microsoft.Extensions.Options.Options.Create(new FixBuildOptions { AllowAgentBuildCommands = true, VerifyOnSubmitLocally = true }));

        await using (var session = await service.CreateSessionAsync(
            "token", "owner", "repo", "abc123", "coolify", ServerConfig, "express", Analysis, CancellationToken.None, unit: null))
        {
            Assert.Null(session.VerificationPlan);
        }

        var result = await service.RunBuildAsync(
            "token", "owner", "repo", "abc123", "coolify", ServerConfig, "express", Analysis, [], CancellationToken.None, unit: null);

        Assert.Empty(runner.Commands);
        Assert.True(result.Succeeded);
        Assert.False(result.Verified);
        Assert.Contains(
            "DeployAt could not tell how to build this app (no detected unit and no configured build command), so the fix was not verified by a build.",
            result.Output,
            StringComparison.Ordinal);
    }

    private static Stream Zipball(params (string Path, string Content)[] files)
    {
        var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, content) in files)
            {
                using var writer = new StreamWriter(archive.CreateEntry(path).Open());
                writer.Write(content);
            }
        }

        stream.Position = 0;
        return stream;
    }

    private sealed class SessionCaptured : Exception;

    private sealed class CapturingRunner : IProcessBuildRunner
    {
        public List<string> Commands { get; } = [];
        public List<string> WorkingDirectories { get; } = [];

        public Task<FixBuildResult> RunAsync(
            string workingDirectory, string? installCommand, string buildCommand, TimeSpan timeout, int maxOutputChars, CancellationToken cancellationToken)
        {
            if (installCommand is not null)
            {
                Commands.Add(installCommand);
            }

            Commands.Add(buildCommand);
            WorkingDirectories.Add(workingDirectory);
            return Task.FromResult(new FixBuildResult(true, 0, string.Empty));
        }

        public Task<FixBuildResult> RunCommandAsync(
            string workingDirectory, string command, TimeSpan timeout, int maxOutputChars, CancellationToken cancellationToken) =>
            throw new NotSupportedException("The verification build never runs an agent command.");
    }
}
