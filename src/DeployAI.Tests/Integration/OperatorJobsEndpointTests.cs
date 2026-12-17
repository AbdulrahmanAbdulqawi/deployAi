using System.Net;
using System.Text.Json;
using DeployAI.Api.Services;
using DeployAI.Core.Deployments;
using DeployAI.Data;
using DeployAI.Data.Entities;
using Hangfire;
using Hangfire.States;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using static DeployAI.Tests.Integration.OperatorFleetEndpointTests;

namespace DeployAI.Tests.Integration;

/// <summary>
/// Whether DeployAt's own background work is running. The hourly sweep and the drift check run
/// unattended; when one stops nobody sees it, and a deploy whose worker died sits "in progress" for
/// hours blocking that app (CLAUDE.md, verification gaps). This endpoint says, for the operator only:
/// which recurring jobs are registered and when each last ran, which jobs failed, and which deploys
/// are stuck past the stale window.
/// </summary>
public class OperatorJobsEndpointTests : IClassFixture<DeployAIWebApplicationFactory>
{
    private static readonly Guid OperatorId = Guid.NewGuid();

    private readonly DeployAIWebApplicationFactory _factory;

    public OperatorJobsEndpointTests(DeployAIWebApplicationFactory factory) => _factory = factory;

    private WebApplicationFactory<Program> Host() =>
        _factory.WithWebHostBuilder(b => b.UseSetting("Platform:OperatorUserIds", OperatorId.ToString()));

    [Fact]
    public async Task AnOperator_SeesRecurringJobs_FailedJobs_AndDeploysStuckPastTheStaleWindow()
    {
        await using var app = Host();
        var owner = await SeedUserAsync(app, "erin-j");
        var project = await SeedProjectAsync(app, owner, "erin-app", ProjectHealthStatus.Healthy);
        var stuck = await SeedInProgressAsync(app, project, DateTimeOffset.UtcNow.AddHours(-5));
        var running = await SeedInProgressAsync(app, project, DateTimeOffset.UtcNow.AddMinutes(-10));

        var marker = $"operator-jobs-test-{Guid.NewGuid():N}";
        string failedJobId;
        using (var scope = app.Services.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<IRecurringJobManager>().AddOrUpdate<ProjectHealthMonitorJob>(
                "project-health-monitor", job => job.RunAsync(CancellationToken.None), "0 * * * *");
            // A job only reaches Failed once AutomaticRetry has given up: before that, Hangfire elects a
            // retry (Scheduled) instead. Seed the state a real job is in after its last attempt.
            var client = scope.ServiceProvider.GetRequiredService<IBackgroundJobClient>();
            failedJobId = client.Create<ProjectHealthMonitorJob>(
                job => job.RunAsync(CancellationToken.None), new ScheduledState(TimeSpan.FromDays(1)));
            using (var connection = scope.ServiceProvider.GetRequiredService<JobStorage>().GetConnection())
            {
                connection.SetJobParameter(failedJobId, "RetryCount", "10");
            }

            client.ChangeState(failedJobId, new FailedState(new InvalidOperationException(marker)));
        }

        using var response = await Client(app, OperatorId).GetAsync("/api/operator/jobs");
        var raw = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;

        var recurring = root.GetProperty("recurring").EnumerateArray().ToDictionary(r => r.GetProperty("id").GetString()!);
        Assert.True(recurring["project-health-monitor"].GetProperty("registered").GetBoolean());
        Assert.Equal("0 * * * *", recurring["project-health-monitor"].GetProperty("cron").GetString());
        Assert.Equal(JsonValueKind.Null, recurring["project-health-monitor"].GetProperty("lastRunAt").ValueKind);
        // Each job DeployAt expects is named even when it is not there: missing is an answer, not a blank.
        Assert.True(recurring.ContainsKey("environment-drift-check"));

        var failed = root.GetProperty("failedJobs").EnumerateArray()
            .Single(j => j.GetProperty("jobId").GetString() == failedJobId);
        Assert.Equal("ProjectHealthMonitorJob.RunAsync", failed.GetProperty("job").GetString());
        Assert.Equal(typeof(InvalidOperationException).FullName, failed.GetProperty("exceptionType").GetString());
        Assert.Contains(marker, failed.GetProperty("message").GetString());

        var stuckIds = root.GetProperty("stuckDeployments").EnumerateArray()
            .Select(d => d.GetProperty("deploymentId").GetGuid()).ToList();
        Assert.Contains(stuck, stuckIds);
        Assert.DoesNotContain(running, stuckIds);
        var stuckRow = root.GetProperty("stuckDeployments").EnumerateArray()
            .Single(d => d.GetProperty("deploymentId").GetGuid() == stuck);
        Assert.Equal("erin-j", stuckRow.GetProperty("owner").GetProperty("gitHubLogin").GetString());
        Assert.Equal(3, root.GetProperty("staleAfterHours").GetDouble());
    }

    [Fact]
    public async Task ASignedInUserWhoIsNotAnOperator_GetsNotFound()
    {
        await using var app = Host();
        var user = await SeedUserAsync(app, "frank-j");

        using var response = await Client(app, user).GetAsync("/api/operator/jobs");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    private static async Task<Guid> SeedInProgressAsync(WebApplicationFactory<Program> app, Guid projectId, DateTimeOffset startedAt)
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        var deployment = new Deployment
        {
            Id = Guid.NewGuid(),
            ProjectId = projectId,
            Branch = "main",
            Status = DeploymentStatuses.InProgress,
            CreatedAt = startedAt,
            StartedAt = startedAt,
        };
        db.Deployments.Add(deployment);
        await db.SaveChangesAsync();
        return deployment.Id;
    }
}
