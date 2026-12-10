using DeployAI.Api.Services;
using DeployAI.Core.Deployments;
using DeployAI.Core.Deployments.Generation;
using DeployAI.Data.Entities;

namespace DeployAI.Tests.Services;

/// <summary>
/// Projects saved before plan item 4.18 can carry the wrong shape, and a fix has to reach them, not only
/// projects made after it. Applyat (2026-12-10) is the fixture: one Coolify compose application saved as
/// two plain targets, a website and a server, both pointing at it. Every deploy then ran both against the
/// one application, and the website's deploy-time Dockerfile overwrote the compose one.
/// </summary>
public class ProjectShapeRepairTests
{
    private const string AppUuid = "sisi00a3mkpk9rldzcx1iwaq";
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void TwoPlainTargetsOnOneCoolifyApp_BecomeOneComposeTarget()
    {
        var (website, server) = ApplyatTargets();

        var lines = ProjectShapeRepair.Repair([website, server], Now);

        var config = DeployTargetConfig.Parse(website.ConfigJson);
        Assert.True(config.IsComposeTarget);
        Assert.Equal(ComposeGenerator.ComposeFileName, config.ComposeFileLocation);
        Assert.Equal("web", config.DomainServiceName);
        Assert.Equal("src/Applyat.Api", config.ComposeServerDirectory);
        Assert.Equal("", config.ComposeServerRootDirectory);
        Assert.Equal("dotnet", config.ComposeServerFramework);
        Assert.Equal(Now, server.RemovedAt);
        Assert.Null(website.RemovedAt);
        Assert.Contains(lines, line => line.Contains("one app", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void RepairingTwice_ChangesNothingTheSecondTime()
    {
        var (website, server) = ApplyatTargets();
        ProjectShapeRepair.Repair([website, server], Now);
        var json = website.ConfigJson;

        var lines = ProjectShapeRepair.Repair([website, server], Now.AddDays(1));

        Assert.Empty(lines);
        Assert.Equal(json, website.ConfigJson);
        Assert.Equal(Now, server.RemovedAt);
    }

    [Fact]
    public void TwoTargetsOnTwoApps_AreLeftAlone()
    {
        var (website, server) = ApplyatTargets();
        server.ProviderProjectId = "another-app";
        var websiteJson = website.ConfigJson;

        var lines = ProjectShapeRepair.Repair([website, server], Now);

        Assert.Empty(lines);
        Assert.Equal(websiteJson, website.ConfigJson);
        Assert.Null(server.RemovedAt);
    }

    [Fact]
    public void ACoolifyComposeAppWithNoComposeFileRecorded_GetsIt()
    {
        var target = new DeployTarget
        {
            Id = Guid.NewGuid(),
            ProviderName = "coolify",
            ProviderProjectId = AppUuid,
            ConfigJson = """{"role":"website","framework":"angular","rootDirectory":"web","coolifyBuildPack":"dockercompose"}"""
        };

        var lines = ProjectShapeRepair.Repair([target], Now);

        Assert.Equal(ComposeGenerator.ComposeFileName, DeployTargetConfig.Parse(target.ConfigJson).ComposeFileLocation);
        Assert.Single(lines);
    }

    [Fact]
    public void ASiteAndAnApiTheUserSplitOntoTwoApplications_AreNotFoldedBack_EvenWithTheSitesOldComposeBuildPack()
    {
        // Plan item 4.17: a user may turn a compose app into two apps in Settings. The site keeps the
        // compose application (whose stored build pack still says dockercompose until a deploy changes
        // it) and the API gets an application of its own. Folding that back into compose would undo the
        // user's choice on their next deploy, and deploy the API twice: once inside the compose file and
        // once on its own application.
        var (website, server) = ApplyatTargets();
        website.ConfigJson = """{"role":"website","framework":"angular","rootDirectory":"web","coolifyBuildPack":"dockercompose"}""";
        server.ProviderProjectId = "api-app";
        var websiteJson = website.ConfigJson;

        var lines = ProjectShapeRepair.Repair([website, server], Now);

        Assert.Empty(lines);
        Assert.Equal(websiteJson, website.ConfigJson);
        Assert.Null(server.RemovedAt);
    }

    private static (DeployTarget Website, DeployTarget Server) ApplyatTargets() =>
    (
        new DeployTarget
        {
            Id = Guid.NewGuid(),
            ProviderName = "coolify",
            ProviderProjectId = AppUuid,
            ConfigJson = """{"rootDirectory":"web","role":"website","outputDirectory":"dist/web/browser","buildCommand":"npm run build","installCommand":"npm ci","framework":"angular","dockerfilePath":"/Dockerfile","buildContextDirectory":"/web","detectionUnitPath":"web","composeFileLocation":null}"""
        },
        new DeployTarget
        {
            Id = Guid.NewGuid(),
            ProviderName = "coolify",
            ProviderProjectId = AppUuid,
            ConfigJson = """{"rootDirectory":"","role":"server","framework":"dotnet","dockerfilePath":"/Dockerfile","serviceDirectory":"src/Applyat.Api","detectionUnitPath":"src/Applyat.Api","composeFileLocation":null}"""
        }
    );
}
