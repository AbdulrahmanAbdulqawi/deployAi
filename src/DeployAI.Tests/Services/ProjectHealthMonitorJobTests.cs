using DeployAI.Api.Services;
using DeployAI.Api.Services.Detection;
using DeployAI.Core.Detection;
using DeployAI.Data.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace DeployAI.Tests.Services;

/// <summary>
/// The hourly sweep's entry point. Besides re-verifying the fleet it ages unused repository snapshots
/// out of the cache (plan 1.21): the cache otherwise grows one row per (repo, sha) for ever. Pruning is
/// housekeeping and must never cost the sweep, and a failed sweep must not leave the table to grow.
/// </summary>
public class ProjectHealthMonitorJobTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 18, 0, 0, TimeSpan.Zero);

    private readonly Mock<IFleetVerificationService> _fleet = new(MockBehavior.Strict);
    private readonly Mock<IRepositorySnapshotStore> _snapshots = new(MockBehavior.Strict);
    private readonly List<string> _calls = [];

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private ProjectHealthMonitorJob Job() =>
        new(_fleet.Object, _snapshots.Object, new FixedClock(Now), NullLogger<ProjectHealthMonitorJob>.Instance);

    private void SweepSucceeds() =>
        _fleet.Setup(f => f.SweepAsync(It.IsAny<Guid?>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback(() => _calls.Add("sweep"))
            .ReturnsAsync(new FleetSweepSummary(1, 0, Now));

    private void PruneReturns(int count) =>
        _snapshots.Setup(s => s.PruneAsync(It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .Callback(() => _calls.Add("prune"))
            .ReturnsAsync(count);

    [Fact]
    public async Task RunAsync_SweepsTheFleet_ThenPrunesSnapshotsUnusedForThirtyDays()
    {
        SweepSucceeds();
        PruneReturns(3);

        await Job().RunAsync(CancellationToken.None);

        Assert.Equal(["sweep", "prune"], _calls);
        _fleet.Verify(f => f.SweepAsync(null, VerificationRunTriggers.Scheduled, It.IsAny<CancellationToken>()), Times.Once);
        _snapshots.Verify(s => s.PruneAsync(Now - TimeSpan.FromDays(30), It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(TimeSpan.FromDays(30), RepositorySnapshotRetention.Unused);
    }

    [Fact]
    public async Task RunAsync_DoesNotFail_WhenPruningThrows()
    {
        SweepSucceeds();
        _snapshots.Setup(s => s.PruneAsync(It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .Callback(() => _calls.Add("prune"))
            .ThrowsAsync(new InvalidOperationException("database unavailable"));

        await Job().RunAsync(CancellationToken.None);

        Assert.Equal(["sweep", "prune"], _calls);
    }

    [Fact]
    public async Task RunAsync_StillPrunes_WhenTheSweepThrows_AndRethrowsTheSweepsException()
    {
        var sweepFailure = new InvalidOperationException("sweep failed");
        _fleet.Setup(f => f.SweepAsync(It.IsAny<Guid?>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback(() => _calls.Add("sweep"))
            .ThrowsAsync(sweepFailure);
        PruneReturns(0);

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => Job().RunAsync(CancellationToken.None));

        Assert.Same(sweepFailure, thrown);
        Assert.Equal(["sweep", "prune"], _calls);
    }

    [Fact]
    public async Task RunAsync_PropagatesCancellationFromPruning()
    {
        SweepSucceeds();
        _snapshots.Setup(s => s.PruneAsync(It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Job().RunAsync(CancellationToken.None));
    }

    [Fact]
    public async Task RunForUserAsync_NeverPrunes()
    {
        SweepSucceeds();
        var user = Guid.NewGuid();

        await Job().RunForUserAsync(user, CancellationToken.None);

        _fleet.Verify(f => f.SweepAsync(user, VerificationRunTriggers.Manual, It.IsAny<CancellationToken>()), Times.Once);
        _snapshots.Verify(s => s.PruneAsync(It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // Plan item 6.6: an app removed or a project deleted leaves its <app>.deployat.com row behind until
    // the record is actually gone. The hourly sweep is what deletes it, for every path that removes an
    // app, so no removal path has to remember to.
    [Fact]
    public async Task RunAsync_ReleasesTheAddressesOfAppsThatAreGone_EvenWhenTheSweepThrows()
    {
        _fleet.Setup(f => f.SweepAsync(It.IsAny<Guid?>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("sweep failed"));
        PruneReturns(0);
        var platform = new Mock<DeployAI.Api.Services.Platform.IPlatformDomainService>();
        platform.Setup(p => p.ReleaseOrphansAsync(It.IsAny<CancellationToken>())).ReturnsAsync(2);
        var job = new ProjectHealthMonitorJob(
            _fleet.Object, _snapshots.Object, new FixedClock(Now), NullLogger<ProjectHealthMonitorJob>.Instance, platform.Object);

        await Assert.ThrowsAsync<InvalidOperationException>(() => job.RunAsync(CancellationToken.None));

        platform.Verify(p => p.ReleaseOrphansAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RunAsync_DoesNotFail_WhenReleasingAddressesThrows()
    {
        SweepSucceeds();
        PruneReturns(0);
        var platform = new Mock<DeployAI.Api.Services.Platform.IPlatformDomainService>();
        platform.Setup(p => p.ReleaseOrphansAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException("dns down"));
        var job = new ProjectHealthMonitorJob(
            _fleet.Object, _snapshots.Object, new FixedClock(Now), NullLogger<ProjectHealthMonitorJob>.Instance, platform.Object);

        await job.RunAsync(CancellationToken.None);

        platform.Verify(p => p.ReleaseOrphansAsync(It.IsAny<CancellationToken>()), Times.Once);
    }
}
