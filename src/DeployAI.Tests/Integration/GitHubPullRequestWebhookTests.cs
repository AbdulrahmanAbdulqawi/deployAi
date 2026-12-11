using System.Net;
using System.Text;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Options;
using DeployAI.Tests.Services;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace DeployAI.Tests.Integration;

/// <summary>
/// Plan item 5.4 through the real endpoint, handler and database: a signed <c>pull_request</c> delivery reaches
/// the preview handler (the webhook endpoint used to answer only pushes) and leaves one preview environment
/// with its deploy queued. Hangfire is replaced so nothing is built.
/// </summary>
public sealed class GitHubPullRequestWebhookTests : IClassFixture<DeployAIWebApplicationFactory>
{
    private const string Secret = "webhook-secret";
    private readonly WebApplicationFactory<Program> _app;
    private readonly Mock<IBackgroundJobClient> _jobs = new();

    public GitHubPullRequestWebhookTests(DeployAIWebApplicationFactory factory)
    {
        _jobs.Setup(j => j.Create(It.IsAny<Job>(), It.IsAny<IState>())).Returns("job-1");
        _app = factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.PostConfigure<GitHubOptions>(o => o.WebhookSecret = Secret);
            services.RemoveAll<IBackgroundJobClient>();
            services.AddSingleton(_jobs.Object);
        }));
    }

    [Fact]
    public async Task AnOpenedPullRequest_CreatesItsPreviewEnvironment_AndQueuesItsDeploy()
    {
        var projectId = Guid.NewGuid();
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
            var userId = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            db.Users.Add(new User { Id = userId, GitHubId = 78, GitHubLogin = $"user-{userId:N}", CreatedAt = now, UpdatedAt = now });
            db.Projects.Add(new Project
            {
                Id = projectId, UserId = userId, Name = "Demo", GitHubRepoFullName = $"tester/pr-{projectId:N}", DefaultBranch = "main",
                PreviewsEnabled = true, CreatedAt = now, UpdatedAt = now
            });
            await db.SaveChangesAsync();
        }

        var payload = $$"""
            {
              "action": "opened",
              "number": 5,
              "pull_request": {
                "number": 5,
                "head": { "ref": "feature/x", "sha": "abc123", "repo": { "full_name": "tester/pr-{{projectId:N}}" } },
                "base": { "ref": "main", "repo": { "full_name": "tester/pr-{{projectId:N}}" } }
              },
              "repository": { "full_name": "tester/pr-{{projectId:N}}" }
            }
            """;
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/webhooks/github")
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        request.Headers.Add("X-GitHub-Event", "pull_request");
        request.Headers.Add("X-Hub-Signature-256", GitHubWebhookHandlerTests.Sign(payload, Secret));

        var response = await _app.CreateClient().SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var check = _app.Services.CreateScope();
        var environment = await check.ServiceProvider.GetRequiredService<DeployAIDbContext>().Environments
            .SingleAsync(e => e.ProjectId == projectId);
        Assert.Equal("pr-5", environment.Name);
        Assert.Equal("abc123", environment.HeadSha);
        _jobs.Verify(j => j.Create(It.Is<Job>(job => job.Method.Name == "RunAsync" && (Guid)job.Args[0] == environment.Id), It.IsAny<IState>()), Times.Once);
    }
}
