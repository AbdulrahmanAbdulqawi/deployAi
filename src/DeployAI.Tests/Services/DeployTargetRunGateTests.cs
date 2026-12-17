using DeployAI.Api.Services;
using DeployAI.Core.Providers;
using DeployAI.Data;
using DeployAI.Data.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace DeployAI.Tests.Services;

/// <summary>
/// One running deploy per app: a deployment target may start only while no other deployment's
/// target of the same app is in progress.
/// </summary>
/// <remarks>
/// Coolify builds whatever commit the application is pinned to, and the pin is one persistent field
/// per application. Two deploys of one app started close together used to overlap: the second's pin
/// replaced the first's before the first was queued, so the first built the second's commit, and the
/// first's release unpinned the second mid-build. Two new containers could also each run the app's
/// migrations at once. These run against a real SQLite database, because the claim is a query plus
/// a write that must see what other workers committed.
/// </remarks>
public class DeployTargetRunGateTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private DeployAIDbContext _db = null!;
    private Guid _projectId;
    private Guid _app;
    private Guid _otherApp;

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        _db = NewContext();
        await _db.Database.EnsureCreatedAsync();

        var userId = Guid.NewGuid();
        var credentialId = Guid.NewGuid();
        _projectId = Guid.NewGuid();
        _app = Guid.NewGuid();
        _otherApp = Guid.NewGuid();
        _db.Users.Add(new User { Id = userId, GitHubId = 1, GitHubLogin = "tester", GitHubTokenEncrypted = [1], CreatedAt = Now });
        _db.ProviderCredentials.Add(new ProviderCredential
        {
            Id = credentialId, UserId = userId, ProviderName = ProviderNameValues.Coolify, TokenEncrypted = [1], CreatedAt = Now
        });
        _db.Projects.Add(new Project
        {
            Id = _projectId,
            UserId = userId,
            Name = "Demo",
            GitHubRepoFullName = "tester/demo",
            DefaultBranch = "main",
            CreatedAt = Now,
            UpdatedAt = Now,
            DeployTargets =
            [
                new DeployTarget
                {
                    Id = _app, ProjectId = _projectId, ProviderName = ProviderNameValues.Coolify, CredentialId = credentialId,
                    ProviderProjectId = "app-1", ConfigJson = """{"role":"server"}""", CreatedAt = Now
                },
                new DeployTarget
                {
                    Id = _otherApp, ProjectId = _projectId, ProviderName = ProviderNameValues.Coolify, CredentialId = credentialId,
                    ProviderProjectId = "app-2", ConfigJson = """{"role":"website"}""", CreatedAt = Now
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
    public async Task ClaimsWhenNoOtherDeployOfTheAppIsRunning()
    {
        var (_, target) = await AddDeploymentAsync(_app);

        var claim = await Gate().ClaimAsync(target, CancellationToken.None);

        Assert.True(claim.Claimed);
        Assert.Null(claim.BlockingDeploymentId);
    }

    [Fact]
    public async Task AClaimMarksTheTargetInProgressFromNow()
    {
        var (_, target) = await AddDeploymentAsync(_app);

        await Gate().ClaimAsync(target, CancellationToken.None);

        var stored = await Fresh().DeploymentTargets.SingleAsync(t => t.Id == target);
        Assert.Equal(DeploymentStatuses.InProgress, stored.Status);
        Assert.Equal(Now, stored.StartedAt);
    }

    [Fact]
    public async Task IsBusyWhileAnotherDeploymentOfTheSameAppIsInProgress()
    {
        var startedAt = Now.AddMinutes(-4);
        var (runningDeployment, _) = await AddDeploymentAsync(_app, DeploymentStatuses.InProgress, startedAt);
        var (_, target) = await AddDeploymentAsync(_app);

        var claim = await Gate().ClaimAsync(target, CancellationToken.None);

        Assert.False(claim.Claimed);
        Assert.Equal(runningDeployment, claim.BlockingDeploymentId);
        Assert.Equal(startedAt, claim.BlockingStartedAt);
        var stored = await Fresh().DeploymentTargets.SingleAsync(t => t.Id == target);
        Assert.Equal(DeploymentStatuses.Pending, stored.Status);
        Assert.Null(stored.StartedAt);
    }

    [Fact]
    public async Task ADeployOfADifferentAppNeverBlocks()
    {
        await AddDeploymentAsync(_otherApp, DeploymentStatuses.InProgress, Now.AddMinutes(-1));
        var (_, target) = await AddDeploymentAsync(_app);

        var claim = await Gate().ClaimAsync(target, CancellationToken.None);

        Assert.True(claim.Claimed);
    }

    [Fact]
    public async Task ARunAbandonedLongerAgoThanStaleAfterDoesNotBlock()
    {
        // A worker that died mid-deploy leaves its target in_progress forever; waiting on it would
        // stop the app from ever deploying again.
        await AddDeploymentAsync(_app, DeploymentStatuses.InProgress, Now - new DeployRunGateOptions().StaleAfter - TimeSpan.FromMinutes(1));
        var (_, target) = await AddDeploymentAsync(_app);

        var claim = await Gate().ClaimAsync(target, CancellationToken.None);

        Assert.True(claim.Claimed);
    }

    [Fact]
    public async Task ACancelledTargetIsNeitherClaimedNorReportedBusy()
    {
        var (_, target) = await AddDeploymentAsync(_app, DeploymentStatuses.Cancelled);

        var claim = await Gate().ClaimAsync(target, CancellationToken.None);

        Assert.False(claim.Claimed);
        Assert.Null(claim.BlockingDeploymentId);
        var stored = await Fresh().DeploymentTargets.SingleAsync(t => t.Id == target);
        Assert.Equal(DeploymentStatuses.Cancelled, stored.Status);
    }

    [Fact]
    public async Task ATargetAlreadyRunningInAnotherWorkerIsNotClaimedAgain()
    {
        // Hangfire hands a job that has run past its invisibility timeout to a second worker while
        // the first is still running it. The claim excluded the target's own row from the busy check
        // and its write matched in_progress, so the second copy claimed too, and both pinned, deployed
        // and released the same app at once: the race this gate exists to close.
        var startedAt = Now.AddMinutes(-5);
        var (_, target) = await AddDeploymentAsync(_app, DeploymentStatuses.InProgress, startedAt);

        var claim = await Gate().ClaimAsync(target, CancellationToken.None);

        Assert.False(claim.Claimed);
        Assert.Null(claim.BlockingDeploymentId);
        var stored = await Fresh().DeploymentTargets.SingleAsync(t => t.Id == target);
        Assert.Equal(DeploymentStatuses.InProgress, stored.Status);
        Assert.Equal(startedAt, stored.StartedAt);
    }

    [Fact]
    public async Task ATargetThatAlreadyFinishedIsNotClaimedAgain()
    {
        // A job dispatched again after its deploy finished must not deploy that commit a second time.
        var (_, target) = await AddDeploymentAsync(_app, DeploymentStatuses.Success, Now.AddMinutes(-20));

        var claim = await Gate().ClaimAsync(target, CancellationToken.None);

        Assert.False(claim.Claimed);
        Assert.Null(claim.BlockingDeploymentId);
        var stored = await Fresh().DeploymentTargets.SingleAsync(t => t.Id == target);
        Assert.Equal(DeploymentStatuses.Success, stored.Status);
    }

    [Fact]
    public async Task ATargetOfItsOwnLeftInProgressLongerThanStaleAfterIsReclaimed()
    {
        // Its worker died: a retry of the same job is the only thing that will ever finish it.
        var (_, target) = await AddDeploymentAsync(
            _app, DeploymentStatuses.InProgress, Now - new DeployRunGateOptions().StaleAfter - TimeSpan.FromMinutes(1));

        var claim = await Gate().ClaimAsync(target, CancellationToken.None);

        Assert.True(claim.Claimed);
        var stored = await Fresh().DeploymentTargets.SingleAsync(t => t.Id == target);
        Assert.Equal(Now, stored.StartedAt);
    }

    // Plan item 2.18: restore pins and deploys an app outside the claim, so it asks first, read-only,
    // whether a run is in progress under the same rule ClaimAsync blocks on.
    [Fact]
    public async Task FindRunInProgress_FindsARunYoungerThanStaleAfter()
    {
        var startedAt = Now.AddMinutes(-4);
        var (runningDeployment, running) = await AddDeploymentAsync(_app, DeploymentStatuses.InProgress, startedAt);

        var run = await Gate().FindRunInProgressAsync(_app, CancellationToken.None);

        Assert.NotNull(run);
        Assert.Equal(runningDeployment, run!.DeploymentId);
        Assert.Equal(startedAt, run.StartedAt);
        var stored = await Fresh().DeploymentTargets.SingleAsync(t => t.Id == running);
        Assert.Equal(DeploymentStatuses.InProgress, stored.Status);
        Assert.Equal(startedAt, stored.StartedAt);
    }

    [Fact]
    public async Task FindRunInProgress_IgnoresAStaleRun_AFinishedRun_AndAnotherAppsRun()
    {
        await AddDeploymentAsync(_app, DeploymentStatuses.InProgress, Now - new DeployRunGateOptions().StaleAfter - TimeSpan.FromMinutes(1));
        await AddDeploymentAsync(_app, DeploymentStatuses.Success, Now.AddMinutes(-2));
        await AddDeploymentAsync(_app, DeploymentStatuses.Failed, Now.AddMinutes(-1));
        await AddDeploymentAsync(_otherApp, DeploymentStatuses.InProgress, Now.AddMinutes(-1));

        var run = await Gate().FindRunInProgressAsync(_app, CancellationToken.None);

        Assert.Null(run);
    }

    [Fact]
    public async Task FindRunInProgress_WritesNothing_EvenForAPendingTarget()
    {
        var (_, pending) = await AddDeploymentAsync(_app);

        var run = await Gate().FindRunInProgressAsync(_app, CancellationToken.None);

        Assert.Null(run);
        var stored = await Fresh().DeploymentTargets.SingleAsync(t => t.Id == pending);
        Assert.Equal(DeploymentStatuses.Pending, stored.Status);
        Assert.Null(stored.StartedAt);
    }

    private DeployTargetRunGate Gate() => new(
        _db,
        new ManualTimeProvider(Now),
        Microsoft.Extensions.Options.Options.Create(new DeployRunGateOptions()),
        NullLogger<DeployTargetRunGate>.Instance);

    private DeployAIDbContext NewContext() =>
        new(new DbContextOptionsBuilder<DeployAIDbContext>().UseSqlite(_connection).Options);

    private DeployAIDbContext Fresh()
    {
        _db.ChangeTracker.Clear();
        return _db;
    }

    private async Task<(Guid DeploymentId, Guid TargetId)> AddDeploymentAsync(
        Guid deployTargetId,
        string status = DeploymentStatuses.Pending,
        DateTimeOffset? startedAt = null)
    {
        var deploymentId = Guid.NewGuid();
        var targetId = Guid.NewGuid();
        _db.Deployments.Add(new Deployment
        {
            Id = deploymentId,
            ProjectId = _projectId,
            Branch = "main",
            CreatedAt = Now,
            Targets =
            [
                new DeploymentTarget
                {
                    Id = targetId,
                    DeploymentId = deploymentId,
                    DeployTargetId = deployTargetId,
                    ProviderName = ProviderNameValues.Coolify,
                    Status = status,
                    StartedAt = startedAt
                }
            ]
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        return (deploymentId, targetId);
    }
}

/// <summary>A run gate that always lets the target start, for tests that are not about overlap.</summary>
internal sealed class PassThroughRunGate : IDeployTargetRunGate
{
    public static readonly PassThroughRunGate Instance = new();

    public Task<RunGateClaim> ClaimAsync(Guid deploymentTargetId, CancellationToken cancellationToken) =>
        Task.FromResult(new RunGateClaim(true, null, null));

    public Task<RunInTheWay?> FindRunInProgressAsync(Guid deployTargetId, CancellationToken cancellationToken) =>
        Task.FromResult<RunInTheWay?>(null);
}

/// <summary>
/// A clock that moves only when a test moves it, so a run that waits between polls can be held at
/// its wait and released on cue. With <see cref="AutoAdvance"/>, every wait completes at once and
/// moves the clock by its length, so a long wait runs through without sleeping.
/// </summary>
internal sealed class ManualTimeProvider(DateTimeOffset? start = null) : TimeProvider
{
    private readonly object _gate = new();
    private readonly List<ManualTimer> _timers = [];
    private DateTimeOffset _now = start ?? new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    public bool AutoAdvance { get; init; }

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
        {
            return _now;
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        if (AutoAdvance)
        {
            lock (_gate)
            {
                _now += dueTime;
            }

            ThreadPool.QueueUserWorkItem(_ => timer.Fire());
            return timer;
        }

        lock (_gate)
        {
            timer.DueAt = _now + dueTime;
            _timers.Add(timer);
        }

        return timer;
    }

    /// <summary>Waits (in real time, bounded) until something is waiting on this clock.</summary>
    public async Task<bool> WaitForTimerAsync(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            lock (_gate)
            {
                if (_timers.Count > 0)
                {
                    return true;
                }
            }

            await Task.Delay(10);
        }

        return false;
    }

    public void Advance(TimeSpan by)
    {
        List<ManualTimer> due;
        lock (_gate)
        {
            _now += by;
            due = _timers.Where(t => t.DueAt <= _now).ToList();
            foreach (var timer in due)
            {
                _timers.Remove(timer);
            }
        }

        foreach (var timer in due)
        {
            timer.Fire();
        }
    }

    private void Remove(ManualTimer timer)
    {
        lock (_gate)
        {
            _timers.Remove(timer);
        }
    }

    private sealed class ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state) : ITimer
    {
        public DateTimeOffset DueAt { get; set; }

        public void Fire() => callback(state);

        public bool Change(TimeSpan dueTime, TimeSpan period) => false;

        public void Dispose() => owner.Remove(this);

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>The gate is what the real host hands the job runner, with its documented defaults.</summary>
public class DeployTargetRunGateWiringTests : IClassFixture<DeployAI.Tests.Integration.DeployAIWebApplicationFactory>
{
    private readonly DeployAI.Tests.Integration.DeployAIWebApplicationFactory _factory;

    public DeployTargetRunGateWiringTests(DeployAI.Tests.Integration.DeployAIWebApplicationFactory factory) => _factory = factory;

    [Fact]
    public void TheHostResolvesTheJobRunnerAndTheRealRunGateWithDefaultTimings()
    {
        using var scope = _factory.Services.CreateScope();

        Assert.NotNull(scope.ServiceProvider.GetRequiredService<DeploymentJobRunner>());
        Assert.IsType<DeployTargetRunGate>(scope.ServiceProvider.GetRequiredService<IDeployTargetRunGate>());
        var options = scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<DeployRunGateOptions>>().Value;
        Assert.Equal(TimeSpan.FromSeconds(15), options.PollInterval);
        Assert.Equal(TimeSpan.FromMinutes(45), options.MaxWait);
        Assert.Equal(TimeSpan.FromHours(3), options.StaleAfter);
    }
}
