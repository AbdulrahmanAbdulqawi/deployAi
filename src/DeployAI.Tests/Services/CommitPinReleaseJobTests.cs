using System.Net;
using System.Text.Json;
using DeployAI.Api.Services;
using DeployAI.Core.Providers;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Providers.Coolify;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.Services;

/// <summary>
/// The release half of a pin set by something that does not wait for its own deploy — restore.
/// It must wait for the deploy to finish, then take the pin off whatever the outcome.
/// </summary>
public class CommitPinReleaseJobTests
{
    private const string InstanceUrl = "https://coolify.example.com";

    [Fact]
    public async Task RunAsync_WaitsForTheDeploymentToFinishAndThenReleasesThePin()
    {
        var statuses = new Queue<string>(["queued", "in_progress", "finished"]);
        var requests = new List<(HttpMethod Method, string Path, string? Body)>();
        var handler = Record(requests, () => statuses.Count > 1 ? statuses.Dequeue() : statuses.Peek());

        var (job, deployTargetId) = await CreateAsync(handler);
        await job.RunAsync(deployTargetId, "dep-restore", CancellationToken.None);

        var statusReads = requests.Count(r => r.Method == HttpMethod.Get);
        var release = requests.FindLastIndex(r => r.Method == HttpMethod.Patch);
        Assert.Equal(3, statusReads);
        Assert.Equal(requests.Count - 1, release);
        Assert.Equal("HEAD", JsonDocument.Parse(requests[release].Body!).RootElement.GetProperty("git_commit_sha").GetString());
    }

    [Fact]
    public async Task RunAsync_ReleasesThePinWhenTheDeploymentFails()
    {
        var requests = new List<(HttpMethod Method, string Path, string? Body)>();
        var handler = Record(requests, () => "failed");

        var (job, deployTargetId) = await CreateAsync(handler);
        await job.RunAsync(deployTargetId, "dep-restore", CancellationToken.None);

        Assert.Equal(HttpMethod.Patch, requests[^1].Method);
    }

    [Fact]
    public async Task RunAsync_ReleasesThePinWhenTheStatusCannotBeRead()
    {
        var requests = new List<(HttpMethod Method, string Path, string? Body)>();
        var handler = Record(requests, () => null);

        var (job, deployTargetId) = await CreateAsync(handler);
        await job.RunAsync(deployTargetId, "dep-restore", CancellationToken.None);

        Assert.Equal(HttpMethod.Patch, requests[^1].Method);
    }

    [Fact]
    public async Task RunAsync_ReleasesThePinWhenTheDeploymentNeverFinishes()
    {
        var requests = new List<(HttpMethod Method, string Path, string? Body)>();
        var handler = Record(requests, () => "in_progress");

        var (job, deployTargetId) = await CreateAsync(handler, maxWait: TimeSpan.FromMilliseconds(50));
        await job.RunAsync(deployTargetId, "dep-restore", CancellationToken.None);

        Assert.Equal(HttpMethod.Patch, requests[^1].Method);
    }

    /// <param name="status">What each status read reports; null makes the read fail.</param>
    private static MockHttpMessageHandler Record(
        List<(HttpMethod Method, string Path, string? Body)> requests,
        Func<string?> status)
    {
        var handler = new MockHttpMessageHandler();
        handler.Fallback.Respond(request =>
        {
            requests.Add((request.Method, request.RequestUri!.AbsolutePath, request.Content?.ReadAsStringAsync().Result));
            if (request.Method == HttpMethod.Get && request.RequestUri.AbsolutePath.EndsWith("/deployments/dep-restore"))
            {
                var current = status();
                return current is null
                    ? new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("{}") }
                    : new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent($$"""{"deployment_uuid":"dep-restore","status":"{{current}}"}""")
                    };
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        });
        return handler;
    }

    private static async Task<(CommitPinReleaseJob Job, Guid DeployTargetId)> CreateAsync(
        MockHttpMessageHandler handler,
        TimeSpan? maxWait = null)
    {
        var db = new DeployAIDbContext(new DbContextOptionsBuilder<DeployAIDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);
        var credentialId = Guid.NewGuid();
        var deployTargetId = Guid.NewGuid();
        db.ProviderCredentials.Add(new ProviderCredential
        {
            Id = credentialId,
            UserId = Guid.NewGuid(),
            ProviderName = ProviderNameValues.Coolify,
            TokenEncrypted = [1],
            CreatedAt = DateTimeOffset.UtcNow
        });
        db.DeployTargets.Add(new DeployTarget
        {
            Id = deployTargetId,
            ProjectId = Guid.NewGuid(),
            ProviderName = ProviderNameValues.Coolify,
            CredentialId = credentialId,
            ProviderProjectId = "app-uuid-1",
            CreatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();

        var providers = new Mock<IProviderFactory>();
        providers.Setup(f => f.GetProvider(ProviderNameValues.Coolify))
            .Returns(new CoolifyProvider(handler.ToHttpClient()));
        var tokens = new Mock<IProviderCredentialTokenService>();
        tokens.Setup(t => t.GetTokenAsync(It.IsAny<ProviderCredential>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CoolifyCredentialStorage.Serialize(InstanceUrl, "coolify-token"));

        var job = new CommitPinReleaseJob(db, providers.Object, tokens.Object, NullLogger<CommitPinReleaseJob>.Instance)
        {
            PollInterval = TimeSpan.Zero,
            MaxWait = maxWait ?? TimeSpan.FromMinutes(1)
        };
        return (job, deployTargetId);
    }
}
