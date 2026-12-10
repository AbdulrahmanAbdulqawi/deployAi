using DeployAI.Api.Services.Releases;
using DeployAI.Core.Deployments;
using DeployAI.Core.Providers;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Tests.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace DeployAI.Tests.Services.Releases;

/// <summary>
/// Plan item 4.5 (doc 14, DD-14): at most one running and one pending deployment per project. A new
/// push replaces every deployment that has not started; one that has started is never touched.
/// </summary>
/// <remarks>
/// The webhook used to drop a push outright while any deployment was pending or running, so the newest
/// commit never deployed until somebody pushed again. These run against a real SQLite database because
/// the supersede is a conditional write that must lose cleanly to a run that claimed a target first.
/// </remarks>
public class DeploymentCoalescerTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private DeployAIDbContext _db = null!;
    private Guid _projectId;
    private Guid _server;
    private Guid _website;

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        _db = NewContext();
        await _db.Database.EnsureCreatedAsync();

        var userId = Guid.NewGuid();
        var credentialId = Guid.NewGuid();
        _projectId = Guid.NewGuid();
        _server = Guid.NewGuid();
        _website = Guid.NewGuid();
        _db.Users.Add(new User { Id = userId, GitHubId = 1, GitHubLogin = "tester", GitHubTokenEncrypted = [1], CreatedAt = Now });
        _db.ProviderCredentials.Add(new ProviderCredential
        {
            Id = credentialId, UserId = userId, ProviderName = ProviderNameValues.Coolify, TokenEncrypted = [1], CreatedAt = Now
        });
        _db.Projects.Add(new Project
        {
            Id = _projectId, UserId = userId, Name = "Demo", GitHubRepoFullName = "tester/demo", DefaultBranch = "main",
            CreatedAt = Now, UpdatedAt = Now,
            DeployTargets =
            [
                new DeployTarget
                {
                    Id = _server, ProjectId = _projectId, ProviderName = ProviderNameValues.Coolify, CredentialId = credentialId,
                    ProviderProjectId = "api", ConfigJson = """{"role":"server"}""", CreatedAt = Now
                },
                new DeployTarget
                {
                    Id = _website, ProjectId = _projectId, ProviderName = ProviderNameValues.Coolify, CredentialId = credentialId,
                    ProviderProjectId = "web", ConfigJson = """{"role":"website"}""", CreatedAt = Now
                }
            ]
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        await _connection.DisposeAsync();
    }

    [Fact]
    public async Task APendingDeploymentIsSuperseded_EveryTargetCancelledAsSuperseded_WithOneLineSayingByWhat()
    {
        var pending = await AddDeploymentAsync(DeploymentStatuses.Pending, DeploymentStatuses.Pending, DeploymentStatuses.Pending);

        var superseded = await Coalescer().SupersedePendingAsync(_projectId, "abcdef1234567890", null, CancellationToken.None);

        Assert.Equal(1, superseded);
        await using var fresh = NewContext();
        var deployment = await fresh.Deployments.Include(d => d.Targets).ThenInclude(t => t.Logs).SingleAsync(d => d.Id == pending);
        Assert.Equal(DeploymentStatuses.Cancelled, deployment.Status);
        Assert.Equal(Now, deployment.CompletedAt);
        Assert.All(deployment.Targets, t =>
        {
            Assert.Equal(DeploymentStatuses.Cancelled, t.Status);
            Assert.Equal(ServiceReleaseStageValues.Superseded, t.Stage);
            Assert.Equal(Now, t.CompletedAt);
        });
        var line = Assert.Single(deployment.Targets.SelectMany(t => t.Logs));
        Assert.Equal("Replaced by a newer push (abcdef1) before it started.", line.Line);
    }

    [Fact]
    public async Task APendingDeploymentWithATargetAlreadyStarted_IsLeftToTheRunGate()
    {
        // The run gate claimed the server between the webhook reading "pending" and the supersede:
        // half-cancelling that deployment would strand a running server in a cancelled release.
        var raced = await AddDeploymentAsync(DeploymentStatuses.Pending, DeploymentStatuses.InProgress, DeploymentStatuses.Pending);

        var superseded = await Coalescer().SupersedePendingAsync(_projectId, "abcdef1234567890", null, CancellationToken.None);

        Assert.Equal(0, superseded);
        await AssertUntouchedAsync(raced, DeploymentStatuses.Pending, DeploymentStatuses.InProgress, DeploymentStatuses.Pending);
    }

    [Fact]
    public async Task ATargetClaimedBetweenTheReadAndTheWrite_LeavesTheDeploymentPending()
    {
        // The early guard answers a target that had started before the call; this is the other case, the
        // run gate claiming one after the read and before the conditional UPDATE. The UPDATE then flips
        // fewer rows than the deployment has targets, and cancelling the deployment anyway would strand a
        // running build inside a cancelled release.
        var raced = await AddDeploymentAsync(DeploymentStatuses.Pending, DeploymentStatuses.Pending, DeploymentStatuses.Pending);
        var claimed = new TargetClaimingInterceptor(raced);
        await using var db = new DeployAIDbContext(new DbContextOptionsBuilder<DeployAIDbContext>()
            .UseSqlite(_connection)
            .AddInterceptors(claimed)
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);
        var coalescer = new DeploymentCoalescer(db, new ManualTimeProvider(Now), NullLogger<DeploymentCoalescer>.Instance);

        var superseded = await coalescer.SupersedePendingAsync(_projectId, "abcdef1234567890", null, CancellationToken.None);

        Assert.True(claimed.Fired);
        Assert.Equal(0, superseded);
        await using var fresh = NewContext();
        var deployment = await fresh.Deployments.Include(d => d.Targets).ThenInclude(t => t.Logs).SingleAsync(d => d.Id == raced);
        Assert.Equal(DeploymentStatuses.Pending, deployment.Status);
        Assert.Null(deployment.CompletedAt);
        Assert.All(deployment.Targets, t => Assert.NotEqual(ServiceReleaseStageValues.Superseded, t.Stage));
        Assert.Empty(deployment.Targets.SelectMany(t => t.Logs));
    }

    /// <summary>Starts one target of a deployment just before the supersede's UPDATE of its targets runs.</summary>
    private sealed class TargetClaimingInterceptor(Guid deploymentId) : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public bool Fired { get; private set; }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            System.Data.Common.DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (!Fired && command.CommandText.Contains("UPDATE deployment_targets", StringComparison.Ordinal))
            {
                Fired = true;
                await using var claim = command.Connection!.CreateCommand();
                claim.Transaction = command.Transaction;
                claim.CommandText = $"UPDATE deployment_targets SET \"Status\" = 'in_progress' WHERE \"Id\" = " +
                    $"(SELECT \"Id\" FROM deployment_targets WHERE \"DeploymentId\" = '{deploymentId.ToString().ToUpperInvariant()}' LIMIT 1)";
                await claim.ExecuteNonQueryAsync(cancellationToken);
            }

            return result;
        }
    }

    [Fact]
    public async Task AnInProgressDeploymentIsNeverTouched()
    {
        var running = await AddDeploymentAsync(DeploymentStatuses.InProgress, DeploymentStatuses.InProgress, DeploymentStatuses.Pending);

        var superseded = await Coalescer().SupersedePendingAsync(_projectId, "abcdef1234567890", null, CancellationToken.None);

        Assert.Equal(0, superseded);
        await AssertUntouchedAsync(running, DeploymentStatuses.InProgress, DeploymentStatuses.InProgress, DeploymentStatuses.Pending);
    }

    [Fact]
    public async Task ASkippedTargetIsLeftSkipped_AndDoesNotStopTheRestBeingSuperseded()
    {
        var pending = await AddDeploymentAsync(DeploymentStatuses.Pending, DeploymentStatuses.Pending, DeploymentStatuses.Skipped);

        var superseded = await Coalescer().SupersedePendingAsync(_projectId, null, null, CancellationToken.None);

        Assert.Equal(1, superseded);
        await using var fresh = NewContext();
        var deployment = await fresh.Deployments.Include(d => d.Targets).ThenInclude(t => t.Logs).SingleAsync(d => d.Id == pending);
        Assert.Equal(DeploymentStatuses.Cancelled, deployment.Status);
        var server = deployment.Targets.Single(t => t.DeployTargetId == _server);
        var website = deployment.Targets.Single(t => t.DeployTargetId == _website);
        Assert.Equal(DeploymentStatuses.Cancelled, server.Status);
        Assert.Equal(ServiceReleaseStageValues.Superseded, server.Stage);
        Assert.Equal(DeploymentStatuses.Skipped, website.Status);
        Assert.Equal(ServiceReleaseStageValues.Skipped, website.Stage);
        Assert.Null(website.CompletedAt);
        Assert.Equal("Replaced by a newer push before it started.", Assert.Single(server.Logs).Line);
        Assert.Empty(website.Logs);
    }

    [Fact]
    public async Task AnotherProjectsPendingDeploymentIsNotTouched()
    {
        var pending = await AddDeploymentAsync(DeploymentStatuses.Pending, DeploymentStatuses.Pending, DeploymentStatuses.Pending);

        var superseded = await Coalescer().SupersedePendingAsync(Guid.NewGuid(), "abcdef1234567890", null, CancellationToken.None);

        Assert.Equal(0, superseded);
        await AssertUntouchedAsync(pending, DeploymentStatuses.Pending, DeploymentStatuses.Pending, DeploymentStatuses.Pending);
    }

    private async Task AssertUntouchedAsync(Guid deploymentId, string status, string serverStatus, string websiteStatus)
    {
        await using var fresh = NewContext();
        var deployment = await fresh.Deployments.Include(d => d.Targets).ThenInclude(t => t.Logs).SingleAsync(d => d.Id == deploymentId);
        Assert.Equal(status, deployment.Status);
        Assert.Null(deployment.CompletedAt);
        Assert.Equal(serverStatus, deployment.Targets.Single(t => t.DeployTargetId == _server).Status);
        Assert.Equal(websiteStatus, deployment.Targets.Single(t => t.DeployTargetId == _website).Status);
        Assert.All(deployment.Targets, t => Assert.NotEqual(ServiceReleaseStageValues.Superseded, t.Stage));
        Assert.Empty(deployment.Targets.SelectMany(t => t.Logs));
    }

    private async Task<Guid> AddDeploymentAsync(string status, string serverStatus, string websiteStatus)
    {
        var deployment = new Deployment
        {
            Id = Guid.NewGuid(), ProjectId = _projectId, Branch = "main", Status = status, CreatedAt = Now.AddMinutes(-1),
            GitCommitSha = "0123456789abcdef"
        };
        deployment.Targets.Add(Target(deployment.Id, _server, serverStatus));
        deployment.Targets.Add(Target(deployment.Id, _website, websiteStatus));
        _db.Deployments.Add(deployment);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        return deployment.Id;
    }

    private static DeploymentTarget Target(Guid deploymentId, Guid deployTargetId, string status) => new()
    {
        Id = Guid.NewGuid(),
        DeploymentId = deploymentId,
        DeployTargetId = deployTargetId,
        ProviderName = ProviderNameValues.Coolify,
        Status = status,
        Stage = status switch
        {
            DeploymentStatuses.Skipped => ServiceReleaseStageValues.Skipped,
            DeploymentStatuses.InProgress => ServiceReleaseStageValues.Building,
            _ => ServiceReleaseStageValues.Queued
        },
        StartedAt = status == DeploymentStatuses.InProgress ? Now.AddMinutes(-1) : null
    };

    private DeploymentCoalescer Coalescer() => new(_db, new ManualTimeProvider(Now), NullLogger<DeploymentCoalescer>.Instance);

    private DeployAIDbContext NewContext() =>
        new(new DbContextOptionsBuilder<DeployAIDbContext>()
            .UseSqlite(_connection)
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);
}
