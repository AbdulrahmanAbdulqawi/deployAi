using DeployAI.Api.Services;
using DeployAI.Core.Deployments;
using DeployAI.Core.Deployments.Generation;

namespace DeployAI.Tests.Services;

/// <summary>
/// A file DeployAt writes has exactly one generator for each app shape (plan item 4.20). On Applyat
/// (2026-12-10) setup wrote the compose <c>web/Dockerfile</c>, the deploy-time website generator rewrote
/// the same path as a standalone image, and readiness then refused DeployAt's own file: two writers, one
/// path, and the user could not deploy. A new generator or template that claims a path another already
/// owns fails here, in CI, instead of in someone's repository.
/// </summary>
public class GeneratedFileOwnershipTests
{
    public static TheoryData<string, DeploymentPlanPart[]> Shapes() => new()
    {
        {
            "compose on Coolify",
            [
                new("website", "coolify", "web", Framework: "angular", ComposeFileLocation: ComposeGenerator.ComposeFileName),
                new("server", "coolify", "", "src/Api", Framework: "dotnet", ComposeFileLocation: ComposeGenerator.ComposeFileName)
            ]
        },
        {
            "compose on Coolify, client at the root",
            [
                new("website", "coolify", "", Framework: "angular", ComposeFileLocation: ComposeGenerator.ComposeFileName),
                new("server", "coolify", "api", "api", Framework: "dotnet", ComposeFileLocation: ComposeGenerator.ComposeFileName)
            ]
        },
        {
            "two Coolify apps",
            [
                new("website", "coolify", "web", Framework: "angular"),
                new("server", "coolify", "", "src/Api", Framework: "dotnet")
            ]
        },
        {
            "Vercel and Railway",
            [
                new("website", "vercel", "client", Framework: "angular"),
                new("server", "railway", "", "src/Api", Framework: "dotnet")
            ]
        }
    };

    [Theory]
    [MemberData(nameof(Shapes))]
    public void EveryPath_HasOneOwner(string shape, DeploymentPlanPart[] parts)
    {
        var contested = GeneratedFileOwnership.Claims(parts)
            .GroupBy(claim => claim.Path)
            .Where(group => group.Select(claim => claim.Owner).Distinct().Count() > 1)
            .Select(group => $"{group.Key}: {string.Join(", ", group.Select(claim => claim.Owner).Distinct())}")
            .ToList();

        Assert.True(contested.Count == 0, $"{shape}: {string.Join("; ", contested)}");
    }

    [Fact]
    public void AComposeTarget_GetsNoDeployTimeDockerfile()
    {
        Assert.False(GeneratedFileOwnership.DeployTimeWriterRuns(GeneratedFileOwner.WebsiteDockerfile, "website", isCompose: true));
        Assert.False(GeneratedFileOwnership.DeployTimeWriterRuns(GeneratedFileOwner.ServerDockerfile, "server", isCompose: true));
        Assert.True(GeneratedFileOwnership.DeployTimeWriterRuns(GeneratedFileOwner.WebsiteDockerfile, "website", isCompose: false));
    }
}
