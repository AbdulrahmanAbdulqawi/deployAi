using System.Net;
using System.Text.Json;
using DeployAI.Core.Deployments;
using DeployAI.Data;
using DeployAI.Data.Entities;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using static DeployAI.Tests.Integration.OperatorFleetEndpointTests;

namespace DeployAI.Tests.Integration;

/// <summary>
/// The operator's list of recent failed deploys across every user. It says whose deploy failed, at
/// which stage and why (the classification), and never carries the build output itself: an error
/// excerpt is the user's code and log, which is theirs.
/// </summary>
public class OperatorFailuresEndpointTests : IClassFixture<DeployAIWebApplicationFactory>
{
    private static readonly Guid OperatorId = Guid.NewGuid();
    private const string LogLine = "error CS0103 at Secrets.cs line 12: ApiKey";

    private readonly DeployAIWebApplicationFactory _factory;

    public OperatorFailuresEndpointTests(DeployAIWebApplicationFactory factory) => _factory = factory;

    private WebApplicationFactory<Program> Host() =>
        _factory.WithWebHostBuilder(b => b.UseSetting("Platform:OperatorUserIds", OperatorId.ToString()));

    [Fact]
    public async Task AnOperator_SeesRecentFailedAndPartialDeploys_NewestFirst_WithClassificationButNoLogLines()
    {
        await using var app = Host();
        var alice = await SeedUserAsync(app, "alice-f");
        var bob = await SeedUserAsync(app, "bob-f");
        var aliceApp = await SeedProjectAsync(app, alice, "alice-site", ProjectHealthStatus.Healthy);
        var bobApp = await SeedProjectAsync(app, bob, "bob-api", ProjectHealthStatus.Down);
        var now = DateTimeOffset.UtcNow;

        var failed = await SeedDeploymentAsync(app, bobApp, DeploymentStatuses.Failed, now.AddHours(-1), ReleaseFailureReason.CodeBuild);
        var partial = await SeedDeploymentAsync(app, aliceApp, DeploymentStatuses.Partial, now.AddHours(-2), ReleaseFailureReason.CrashLoop);
        var succeeded = await SeedDeploymentAsync(app, aliceApp, DeploymentStatuses.Success, now.AddMinutes(-30), null);
        var old = await SeedDeploymentAsync(app, bobApp, DeploymentStatuses.Failed, now.AddDays(-3), ReleaseFailureReason.OomKilled);

        var since = Uri.EscapeDataString(now.AddDays(-1).ToString("O"));
        using var response = await Client(app, OperatorId).GetAsync($"/api/operator/deployments/failures?since={since}");
        var raw = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(raw);
        var ids = doc.RootElement.GetProperty("deployments").EnumerateArray()
            .Select(d => d.GetProperty("deploymentId").GetGuid())
            .Where(id => id == failed || id == partial || id == succeeded || id == old)
            .ToList();
        Assert.Equal([failed, partial], ids);

        var first = doc.RootElement.GetProperty("deployments").EnumerateArray()
            .Single(d => d.GetProperty("deploymentId").GetGuid() == failed);
        Assert.Equal("failed", first.GetProperty("status").GetString());
        Assert.Equal("bob-api", first.GetProperty("projectName").GetString());
        Assert.Equal("bob-f", first.GetProperty("owner").GetProperty("gitHubLogin").GetString());
        var target = Assert.Single(first.GetProperty("targets").EnumerateArray());
        Assert.Equal("server", target.GetProperty("role").GetString());
        Assert.Equal("build", target.GetProperty("stage").GetString());
        Assert.Equal("code_build", target.GetProperty("category").GetString());
        Assert.Equal("code_build", target.GetProperty("reason").GetString());
        Assert.Equal(3, target.GetProperty("errorCount").GetInt32());

        Assert.DoesNotContain(LogLine, raw);
        Assert.DoesNotContain("Secrets.cs", raw);
    }

    [Fact]
    public async Task ASignedInUserWhoIsNotAnOperator_GetsNotFound()
    {
        await using var app = Host();
        var user = await SeedUserAsync(app, "dave-f");

        using var response = await Client(app, user).GetAsync("/api/operator/deployments/failures");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    private static async Task<Guid> SeedDeploymentAsync(
        WebApplicationFactory<Program> app,
        Guid projectId,
        string status,
        DateTimeOffset createdAt,
        ReleaseFailureReason? reason)
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        var deployTarget = new DeployTarget
        {
            Id = Guid.NewGuid(),
            ProjectId = projectId,
            ProviderName = "coolify",
            ProviderProjectId = "app-1",
            ConfigJson = """{ "role": "server" }""",
            CreatedAt = createdAt,
        };
        var deployment = new Deployment
        {
            Id = Guid.NewGuid(),
            ProjectId = projectId,
            Branch = "main",
            Status = status,
            CreatedAt = createdAt,
            StartedAt = createdAt,
            CompletedAt = createdAt.AddMinutes(3),
            GitCommitSha = "abc1234",
        };
        db.DeployTargets.Add(deployTarget);
        db.Deployments.Add(deployment);
        db.DeploymentTargets.Add(new DeploymentTarget
        {
            Id = Guid.NewGuid(),
            DeploymentId = deployment.Id,
            DeployTargetId = deployTarget.Id,
            ProviderName = "coolify",
            Status = reason is null ? DeploymentStatuses.Success : DeploymentStatuses.Failed,
            Stage = "build",
            FailureReason = reason is null ? null : "The build failed.",
            FailureAnalysisJson = reason is null
                ? null
                : DeploymentFailureAnalysisJson.ToJson(new DeploymentFailureAnalysis(
                    DeploymentFailureCategory.CodeBuild,
                    "The code does not compile.",
                    LogLine,
                    ["src/Secrets.cs"],
                    CanRequestClaudeFix: true,
                    ErrorCount: 3,
                    Reason: reason)),
        });
        await db.SaveChangesAsync();
        return deployment.Id;
    }
}
