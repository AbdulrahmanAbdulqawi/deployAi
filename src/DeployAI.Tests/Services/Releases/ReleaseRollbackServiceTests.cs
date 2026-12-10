using System.Text;
using System.Text.Json;
using DeployAI.Api.Services;
using DeployAI.Api.Services.Releases;
using DeployAI.Core.Deployments;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.GitHub;
using DeployAI.Infrastructure.Options;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace DeployAI.Tests.Services.Releases;

/// <summary>
/// Plan item 4.7 (doc 14 §3.3, DD-8): the user picks a past live release of one service and production
/// returns to it — from the image Coolify kept when it still has one, otherwise by rebuilding that commit
/// pinned — with the environment it ran with, and automatic deploys held so the next push does not undo it.
/// Against SQLite, because the ledger's promotion is a targeted UPDATE.
/// </summary>
public sealed class ReleaseRollbackServiceTests : IAsyncLifetime
{
    private const string OldSha = "aaaaaaa1111111111111111111111111111111111";
    private const string CurrentSha = "bbbbbbb2222222222222222222222222222222222";
    private const string LegacySha = "ccccccc3333333333333333333333333333333333";

    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly Mock<IDeploymentProvider> _provider = new();
    private readonly Mock<IProviderCommitPinning> _pinning;
    private readonly Mock<IProviderReleaseRollback> _rollback;
    private readonly Mock<IProviderManagement> _management = new();
    private readonly Mock<IBackgroundJobClient> _jobs = new();
    private readonly Mock<IDeployTargetRunGate> _runGate = new();
    private readonly PassthroughEncryption _encryption = new();
    private readonly Mock<IGitHubService> _gitHub = new();
    private DeployAIDbContext _db = null!;

    private Guid _userId;
    private Guid _projectId;
    private Guid _targetId;
    private Guid _oldRelease;
    private Guid _currentRelease;
    private Guid _legacyRelease;

    public ReleaseRollbackServiceTests()
    {
        _pinning = _provider.As<IProviderCommitPinning>();
        _rollback = _provider.As<IProviderReleaseRollback>();
        _provider.SetupGet(p => p.ProviderName).Returns("coolify");
        _provider
            .Setup(p => p.TriggerDeploymentAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeploymentResponse("dep-build", null));
        _provider
            .Setup(p => p.StreamLogsAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Lines("Starting the container"));
        _management
            .Setup(m => m.UpsertEnvVarsAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyList<UpsertProviderEnvVarRequest>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        Retains(OldSha);
        _rollback
            .Setup(r => r.RollbackToCommitAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReleaseRollbackResult(ReleaseRollbackStatus.Queued, "dep-rollback", null));
        _gitHub
            .Setup(g => g.CreateDeploymentAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(GitHubDeploymentId);
        _gitHub
            .Setup(g => g.CreateDeploymentStatusAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(),
                It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _gitHub
            .Setup(g => g.CreateCommitStatusAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
    }

    private const long GitHubDeploymentId = 4242;

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        _db = NewContext();
        await _db.Database.EnsureCreatedAsync();
        await SeedAsync();
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        await _connection.DisposeAsync();
    }

    [Fact]
    public async Task ARetainedCommit_GoesBackFromTheKeptImage_WithoutPinningOrBuilding()
    {
        var outcome = await Service().RollbackAsync(_oldRelease, _userId, CancellationToken.None);

        Assert.True(outcome.Started);
        Assert.Equal(ReleaseRestoreKind.Instant, outcome.RestoreKind);
        _rollback.Verify(r => r.RollbackToCommitAsync(It.IsAny<ProviderCredentials>(), "app-uuid", OldSha, It.IsAny<CancellationToken>()), Times.Once);
        _pinning.Verify(p => p.PinCommitAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
        VerifyNoBuild();

        await using var read = NewContext();
        var deployment = await read.Deployments.Include(d => d.Targets).SingleAsync(d => d.Id == outcome.DeploymentId);
        Assert.Equal(DeploymentTriggeredByValues.Rollback, deployment.TriggeredBy);
        Assert.Equal(OldSha, deployment.GitCommitSha);
        Assert.Equal("the old one", deployment.GitCommitMessage);
        var row = Assert.Single(deployment.Targets);
        Assert.Equal("dep-rollback", row.ProviderDeploymentId);
        Assert.Equal("app-uuid:aaaaaaa", row.ImageTag);
        Assert.Equal("settings-old", row.SettingsHash);
        Assert.Equal("env-old", row.EnvHash);
        var lines = await LinesAsync(row.Id);
        Assert.Contains("Going back to aaaaaaa using the image Coolify kept; nothing is rebuilt.", lines);
        Assert.Contains("Database migrations are not undone by going back.", lines);
        _jobs.Verify(j => j.Create(It.Is<Job>(job => job.Type == typeof(ReleaseRollbackJob) && (Guid)job.Args[0] == row.Id),
            It.IsAny<IState>()), Times.Once);
    }

    [Fact]
    public async Task ACommitNoLongerRetained_IsRebuiltPinned_AndThePinHandedToTheReleaseJob()
    {
        Retains(CurrentSha);

        var outcome = await Service().RollbackAsync(_oldRelease, _userId, CancellationToken.None);

        Assert.Equal(ReleaseRestoreKind.Rebuild, outcome.RestoreKind);
        _rollback.Verify(r => r.RollbackToCommitAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<CancellationToken>()), Times.Never);
        VerifyPinnedRebuild();
        var row = await NewRowAsync(outcome);
        Assert.Contains("Rebuilding aaaaaaa because Coolify no longer keeps its image.", await LinesAsync(row.Id));
        Assert.Contains("Database migrations are not undone by going back.", await LinesAsync(row.Id));
    }

    [Fact]
    public async Task ARollbackCoolifyRefuses_FallsBackToThePinnedRebuild()
    {
        _rollback
            .Setup(r => r.RollbackToCommitAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReleaseRollbackResult(ReleaseRollbackStatus.Rejected, null, "Coolify no longer keeps that image."));

        var outcome = await Service().RollbackAsync(_oldRelease, _userId, CancellationToken.None);

        Assert.Equal(ReleaseRestoreKind.Rebuild, outcome.RestoreKind);
        VerifyPinnedRebuild();
    }

    [Fact]
    public async Task AnImageListThatCouldNotBeRead_RebuildsAndSaysItCouldNotTell_NotThatTheImageIsGone()
    {
        _rollback
            .Setup(r => r.ListRetainedImagesAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RetainedReleaseImages(RetainedImagesStatus.CouldNotCheck, null, [], "Coolify answered 500."));

        var outcome = await Service().RollbackAsync(_oldRelease, _userId, CancellationToken.None);

        Assert.Equal(ReleaseRestoreKind.Rebuild, outcome.RestoreKind);
        VerifyPinnedRebuild();
        var lines = await LinesAsync((await NewRowAsync(outcome)).Id);
        Assert.DoesNotContain("Rebuilding aaaaaaa because Coolify no longer keeps its image.", lines);
        Assert.Contains(lines, l => l.StartsWith("Rebuilding aaaaaaa because DeployAt could not tell", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheEnvironmentTheReleaseRanWith_IsWrittenBackInOneBatch_AndNeverLogged()
    {
        var outcome = await Service().RollbackAsync(_oldRelease, _userId, CancellationToken.None);

        _management.Verify(m => m.UpsertEnvVarsAsync(It.IsAny<ProviderCredentials>(), "app-uuid",
            It.Is<IReadOnlyList<UpsertProviderEnvVarRequest>>(r =>
                r.Count == 2 &&
                r.Any(v => v.Key == "API_KEY" && v.Value == "old-secret") &&
                r.Any(v => v.Key == "MODE" && v.Value == "old")),
            It.IsAny<CancellationToken>()), Times.Once);
        _management.Verify(m => m.UpsertEnvVarAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(),
            It.IsAny<UpsertProviderEnvVarRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.DoesNotContain(await LinesAsync((await NewRowAsync(outcome)).Id), l => l.Contains("old-secret", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnEnvironmentThatCannotBeWritten_SaysSo_AndStillGoesBack()
    {
        _management
            .Setup(m => m.UpsertEnvVarsAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyList<UpsertProviderEnvVarRequest>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("bad gateway"));

        var outcome = await Service().RollbackAsync(_oldRelease, _userId, CancellationToken.None);

        Assert.True(outcome.Started);
        Assert.Contains(await LinesAsync((await NewRowAsync(outcome)).Id), l => l.StartsWith("Could not put back", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GoingBack_PausesAutomaticDeploys()
    {
        await Service().RollbackAsync(_oldRelease, _userId, CancellationToken.None);

        await using var read = NewContext();
        var project = await read.Projects.SingleAsync(p => p.Id == _projectId);
        Assert.True(project.AutoDeployPausedByRollback);
        Assert.NotNull(project.AutoDeployPausedAt);
        Assert.True(project.AutoDeployEnabled);
    }

    [Fact]
    public async Task ResumingAutomaticDeploys_ClearsThePause()
    {
        await Service().RollbackAsync(_oldRelease, _userId, CancellationToken.None);

        await Service().ResumeAutoDeployAsync(_projectId, _userId, CancellationToken.None);

        await using var read = NewContext();
        var project = await read.Projects.SingleAsync(p => p.Id == _projectId);
        Assert.False(project.AutoDeployPausedByRollback);
        Assert.Null(project.AutoDeployPausedAt);
    }

    [Fact]
    public async Task TheCurrentRelease_IsRefused()
    {
        var ex = await Assert.ThrowsAsync<DeployAIException>(() => Service().RollbackAsync(_currentRelease, _userId, CancellationToken.None));

        Assert.Equal("invalid_state", ex.ErrorCode);
        Assert.False(await NewContext().Deployments.AnyAsync(d => d.TriggeredBy == DeploymentTriggeredByValues.Rollback));
    }

    // Plan item 4.39: a failed deploy never moves the current-release pointer, so the release that was live
    // before it is still the "current" one when the user presses Restore. Refusing it as "the one running now"
    // made restore unable to put back the very version it exists to put back.
    [Fact]
    public async Task RestoringTheReleaseStillRecordedCurrent_GoesBackToIt()
    {
        Retains(CurrentSha);

        var outcome = await Service().RestoreReleaseAsync(_currentRelease, _userId, CancellationToken.None);

        Assert.True(outcome.Started);
        Assert.Equal(ReleaseRestoreKind.Instant, outcome.RestoreKind);
        _rollback.Verify(r => r.RollbackToCommitAsync(It.IsAny<ProviderCredentials>(), "app-uuid", CurrentSha, It.IsAny<CancellationToken>()), Times.Once);
        Assert.True((await NewContext().Projects.SingleAsync(p => p.Id == _projectId)).AutoDeployPausedByRollback);
    }

    [Fact]
    public async Task AnotherUsersRelease_IsNotFound()
    {
        var ex = await Assert.ThrowsAsync<DeployAIException>(() => Service().RollbackAsync(_oldRelease, Guid.NewGuid(), CancellationToken.None));

        Assert.Equal("not_found", ex.ErrorCode);
    }

    [Fact]
    public async Task WhileADeployOfTheAppIsRunning_GoingBackStandsAside()
    {
        _runGate
            .Setup(g => g.FindRunInProgressAsync(_targetId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RunInTheWay(Guid.NewGuid(), new DateTimeOffset(2026, 12, 10, 9, 30, 0, TimeSpan.Zero)));

        var outcome = await Service().RollbackAsync(_oldRelease, _userId, CancellationToken.None);

        Assert.False(outcome.Started);
        Assert.Null(outcome.DeploymentId);
        Assert.Contains("2026-12-10 09:30 UTC is still running", outcome.Message);
        VerifyNoBuild();
        _rollback.Verify(r => r.RollbackToCommitAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<CancellationToken>()), Times.Never);
        await using var read = NewContext();
        Assert.False(await read.Deployments.AnyAsync(d => d.TriggeredBy == DeploymentTriggeredByValues.Rollback));
        Assert.False((await read.Projects.SingleAsync(p => p.Id == _projectId)).AutoDeployPausedByRollback);
    }

    [Fact]
    public async Task TheJob_OnSuccess_PromotesTheRollback_AndMarksTheReleaseItLeftRolledBack()
    {
        var outcome = await Service().RollbackAsync(_oldRelease, _userId, CancellationToken.None);
        _provider
            .Setup(p => p.GetStatusAsync(It.IsAny<ProviderCredentials>(), "dep-rollback", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeploymentStatus(DeploymentStatusKind.Success, "https://app.example.com", null));

        await RunJobAsync(outcome.DeploymentTargetId!.Value);

        await using var read = NewContext();
        Assert.Equal(outcome.DeploymentTargetId, (await read.DeployTargets.SingleAsync(t => t.Id == _targetId)).CurrentReleaseId);
        var row = await read.DeploymentTargets.Include(t => t.Deployment).SingleAsync(t => t.Id == outcome.DeploymentTargetId);
        Assert.Equal(ServiceReleaseStageValues.Live, row.Stage);
        Assert.Equal(DeploymentStatuses.Success, row.Status);
        Assert.Equal(DeploymentStatuses.Success, row.Deployment.Status);
        Assert.Equal(ServiceReleaseStageValues.RolledBack, (await read.DeploymentTargets.SingleAsync(t => t.Id == _currentRelease)).Stage);
        Assert.Contains("Starting the container", await LinesAsync(row.Id));
    }

    [Fact]
    public async Task TheJob_OnFailure_LeavesThePointerWhereItWas()
    {
        var outcome = await Service().RollbackAsync(_oldRelease, _userId, CancellationToken.None);
        _provider
            .Setup(p => p.GetStatusAsync(It.IsAny<ProviderCredentials>(), "dep-rollback", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeploymentStatus(DeploymentStatusKind.Failed, null, "container exited"));

        await RunJobAsync(outcome.DeploymentTargetId!.Value);

        await using var read = NewContext();
        Assert.Equal(_currentRelease, (await read.DeployTargets.SingleAsync(t => t.Id == _targetId)).CurrentReleaseId);
        var row = await read.DeploymentTargets.Include(t => t.Deployment).SingleAsync(t => t.Id == outcome.DeploymentTargetId);
        Assert.Equal(ServiceReleaseStageValues.Failed, row.Stage);
        Assert.Equal(DeploymentStatuses.Failed, row.Deployment.Status);
        Assert.Equal(ServiceReleaseStageValues.Live, (await read.DeploymentTargets.SingleAsync(t => t.Id == _currentRelease)).Stage);
    }

    [Fact]
    public async Task TheList_HoldsLiveReleasesNewestFirst_WithHowEachWouldComeBack()
    {
        var releases = await Service().ListReleasesAsync(_projectId, _userId, CancellationToken.None);

        var service = Assert.Single(releases.Services);
        Assert.Equal(_targetId, service.DeployTargetId);
        Assert.Equal(new[] { _currentRelease, _oldRelease, _legacyRelease }, service.Releases.Select(r => r.DeploymentTargetId).ToArray());
        var current = service.Releases[0];
        Assert.True(current.IsCurrent);
        var old = service.Releases[1];
        Assert.False(old.IsCurrent);
        Assert.True(old.HasEnvSnapshot);
        Assert.Equal(ReleaseRestoreKind.Instant, old.RestoreKind);
        Assert.Equal(OldSha, old.CommitSha);
        var legacy = service.Releases[2];
        Assert.False(legacy.HasEnvSnapshot);
        Assert.Equal(ReleaseRestoreKind.Rebuild, legacy.RestoreKind);
    }

    [Fact]
    public async Task TheList_SaysUnknown_WhenTheKeptImagesCouldNotBeRead()
    {
        _rollback
            .Setup(r => r.ListRetainedImagesAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RetainedReleaseImages(RetainedImagesStatus.CouldNotCheck, null, [], "Coolify answered 500."));

        var releases = await Service().ListReleasesAsync(_projectId, _userId, CancellationToken.None);

        var old = releases.Services.Single().Releases.Single(r => r.DeploymentTargetId == _oldRelease);
        Assert.Equal(ReleaseRestoreKind.Unknown, old.RestoreKind);
        Assert.Equal("Coolify answered 500.", old.RestoreReason);
    }

    [Fact]
    public async Task ARebuildThatCannotStart_SaysTheSettingsWerePutBack_AndAnswersCouldNotStart()
    {
        Retains(CurrentSha);
        _provider
            .Setup(p => p.TriggerDeploymentAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("bad gateway"));

        var outcome = await Service().RollbackAsync(_oldRelease, _userId, CancellationToken.None);

        Assert.True(outcome.CouldNotStart);
        Assert.Contains("already put back", outcome.Message);
        var row = await NewRowAsync(outcome);
        Assert.Equal(DeploymentStatuses.Failed, row.Status);
        Assert.Contains(await LinesAsync(row.Id), l => l.StartsWith("Could not start rebuilding", StringComparison.Ordinal) && l.Contains("already put back", StringComparison.Ordinal));
        await using var read = NewContext();
        Assert.Equal(_currentRelease, (await read.DeployTargets.SingleAsync(t => t.Id == _targetId)).CurrentReleaseId);
    }

    [Fact]
    public async Task ARollbackThatStarts_IsNotCouldNotStart()
    {
        var outcome = await Service().RollbackAsync(_oldRelease, _userId, CancellationToken.None);

        Assert.False(outcome.CouldNotStart);
    }

    [Fact]
    public async Task TheJob_OnFailure_SaysTheSettingsWerePutBack_OnlyWhenTheyWere()
    {
        var withSnapshot = await Service().RollbackAsync(_oldRelease, _userId, CancellationToken.None);
        _provider
            .Setup(p => p.GetStatusAsync(It.IsAny<ProviderCredentials>(), "dep-rollback", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeploymentStatus(DeploymentStatusKind.Failed, null, "container exited"));
        await RunJobAsync(withSnapshot.DeploymentTargetId!.Value);

        Assert.Contains(await LinesAsync(withSnapshot.DeploymentTargetId!.Value),
            l => l.Contains("did not finish", StringComparison.Ordinal) && l.Contains("already put back", StringComparison.Ordinal));

        // The legacy release recorded no settings: nothing was written back, so nothing is claimed.
        var withoutSnapshot = await Service().RollbackAsync(_legacyRelease, _userId, CancellationToken.None);
        await RunJobAsync(withoutSnapshot.DeploymentTargetId!.Value);

        Assert.DoesNotContain(await LinesAsync(withoutSnapshot.DeploymentTargetId!.Value),
            l => l.Contains("already put back", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ARollbackCoolifyQueuedWithNoDeploymentId_IsNotClaimedLive_AndThePointerStays()
    {
        _rollback
            .Setup(r => r.RollbackToCommitAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReleaseRollbackResult(ReleaseRollbackStatus.Queued, null, "Coolify did not say which deployment it is."));
        var outcome = await Service().RollbackAsync(_oldRelease, _userId, CancellationToken.None);

        await RunJobAsync(outcome.DeploymentTargetId!.Value);

        await using var read = NewContext();
        Assert.Equal(_currentRelease, (await read.DeployTargets.SingleAsync(t => t.Id == _targetId)).CurrentReleaseId);
        var row = await read.DeploymentTargets.SingleAsync(t => t.Id == outcome.DeploymentTargetId);
        Assert.Equal(DeploymentStatuses.Failed, row.Status);
        Assert.Contains(await LinesAsync(row.Id), l => l.StartsWith("DeployAt cannot watch this rollback finish", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AProviderThatCannotPinOrKeepImages_IsRefused_AndListedAsUnavailable()
    {
        var plain = new Mock<IDeploymentProvider>();
        plain.SetupGet(p => p.ProviderName).Returns("coolify");

        var ex = await Assert.ThrowsAsync<DeployAIException>(() => Service(plain.Object).RollbackAsync(_oldRelease, _userId, CancellationToken.None));
        var releases = await Service(plain.Object).ListReleasesAsync(_projectId, _userId, CancellationToken.None);

        Assert.Equal("invalid_state", ex.ErrorCode);
        Assert.Equal(ReleaseRollbackService.NotSupportedMessage, ex.Message);
        Assert.All(releases.Services.Single().Releases, r => Assert.Equal(ReleaseRestoreKind.Unavailable, r.RestoreKind));
        Assert.False(await NewContext().Deployments.AnyAsync(d => d.TriggeredBy == DeploymentTriggeredByValues.Rollback));
    }

    [Fact]
    public async Task AReleaseWithNoRecordedCommit_IsRefused_AndListedAsUnavailable()
    {
        await using (var write = NewContext())
        {
            var deployment = await write.Deployments.SingleAsync(d => d.Targets.Any(t => t.Id == _oldRelease));
            deployment.GitCommitSha = null;
            await write.SaveChangesAsync();
        }

        var ex = await Assert.ThrowsAsync<DeployAIException>(() => Service().RollbackAsync(_oldRelease, _userId, CancellationToken.None));
        var releases = await Service().ListReleasesAsync(_projectId, _userId, CancellationToken.None);

        Assert.Equal("invalid_state", ex.ErrorCode);
        var old = releases.Services.Single().Releases.Single(r => r.DeploymentTargetId == _oldRelease);
        Assert.Equal(ReleaseRestoreKind.Unavailable, old.RestoreKind);
        Assert.Equal("This version's commit was not recorded.", old.RestoreReason);
        VerifyNoBuild();
    }

    // Plan item 4.38: a rollback tells GitHub what it is doing the way every deploy run does since 4.9.

    [Fact]
    public async Task GoingBack_OpensAGitHubDeploymentOfThatCommit_InProgress_AndKeepsItsIdForTheJob()
    {
        var outcome = await Service().RollbackAsync(_oldRelease, _userId, CancellationToken.None);

        _gitHub.Verify(g => g.CreateDeploymentAsync(It.IsAny<string>(), "tester", "demo", OldSha,
            GitHubReleaseStatusReporter.EnvironmentName, "Rolling back to aaaaaaa", It.IsAny<CancellationToken>()), Times.Once);
        VerifyDeploymentStatus("in_progress", Times.Once());
        var row = await NewRowAsync(outcome);
        Assert.Equal(GitHubDeploymentId, DeploymentJobRunner.ReadGitHubDeploymentId(row.ProvenanceJson));
    }

    [Fact]
    public async Task ARollbackThatGoesLive_FinishesItsGitHubDeployment_AsSuccess_WithTheLiveUrl()
    {
        var outcome = await Service().RollbackAsync(_oldRelease, _userId, CancellationToken.None);
        _provider
            .Setup(p => p.GetStatusAsync(It.IsAny<ProviderCredentials>(), "dep-rollback", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeploymentStatus(DeploymentStatusKind.Success, "https://app.example.com", null));

        await RunJobAsync(outcome.DeploymentTargetId!.Value);

        _gitHub.Verify(g => g.CreateDeploymentStatusAsync(It.IsAny<string>(), "tester", "demo", GitHubDeploymentId, "success",
            "https://app.example.com", It.IsAny<string?>(), It.Is<string>(d => d.Contains("aaaaaaa", StringComparison.Ordinal)),
            It.IsAny<CancellationToken>()), Times.Once);
        VerifyDeploymentStatus("failure", Times.Never());
        VerifyDeploymentStatus("error", Times.Never());
    }

    [Fact]
    public async Task ARollbackThatFails_FinishesItsGitHubDeployment_AsFailure_SayingTheOldVersionStaysLive()
    {
        var outcome = await Service().RollbackAsync(_oldRelease, _userId, CancellationToken.None);
        _provider
            .Setup(p => p.GetStatusAsync(It.IsAny<ProviderCredentials>(), "dep-rollback", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeploymentStatus(DeploymentStatusKind.Failed, null, "container exited"));

        await RunJobAsync(outcome.DeploymentTargetId!.Value);

        _gitHub.Verify(g => g.CreateDeploymentStatusAsync(It.IsAny<string>(), "tester", "demo", GitHubDeploymentId, "failure",
            It.IsAny<string?>(), It.IsAny<string?>(),
            It.Is<string>(d => d.Contains("aaaaaaa", StringComparison.Ordinal) && d.Contains("stays live", StringComparison.Ordinal)),
            It.IsAny<CancellationToken>()), Times.Once);
        VerifyDeploymentStatus("success", Times.Never());
    }

    [Fact]
    public async Task ARollbackThatCannotStart_FinishesItsGitHubDeployment_AsError_NotLeftInProgress()
    {
        Retains(CurrentSha);
        _provider
            .Setup(p => p.TriggerDeploymentAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("bad gateway"));

        var outcome = await Service().RollbackAsync(_oldRelease, _userId, CancellationToken.None);

        Assert.True(outcome.CouldNotStart);
        VerifyDeploymentStatus("in_progress", Times.Once());
        _gitHub.Verify(g => g.CreateDeploymentStatusAsync(It.IsAny<string>(), "tester", "demo", GitHubDeploymentId, "error",
            It.IsAny<string?>(), It.IsAny<string?>(), It.Is<string>(d => d.Contains("aaaaaaa", StringComparison.Ordinal)),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ARollbackDeployAtCannotWatch_FinishesItsGitHubDeployment_AsError()
    {
        _rollback
            .Setup(r => r.RollbackToCommitAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReleaseRollbackResult(ReleaseRollbackStatus.Queued, null, "Coolify did not say which deployment it is."));
        var outcome = await Service().RollbackAsync(_oldRelease, _userId, CancellationToken.None);

        await RunJobAsync(outcome.DeploymentTargetId!.Value);

        VerifyDeploymentStatus("error", Times.Once());
        VerifyDeploymentStatus("failure", Times.Never());
    }

    [Fact]
    public async Task GitHubFailing_NeverFailsTheRollback()
    {
        _gitHub
            .Setup(g => g.CreateDeploymentAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("github down"));
        _gitHub
            .Setup(g => g.CreateCommitStatusAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("github down"));
        var outcome = await Service().RollbackAsync(_oldRelease, _userId, CancellationToken.None);
        _provider
            .Setup(p => p.GetStatusAsync(It.IsAny<ProviderCredentials>(), "dep-rollback", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeploymentStatus(DeploymentStatusKind.Success, "https://app.example.com", null));

        await RunJobAsync(outcome.DeploymentTargetId!.Value);

        Assert.True(outcome.Started);
        Assert.False(outcome.CouldNotStart);
        _gitHub.Verify(g => g.CreateDeploymentAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        await using var read = NewContext();
        Assert.Equal(outcome.DeploymentTargetId, (await read.DeployTargets.SingleAsync(t => t.Id == _targetId)).CurrentReleaseId);
    }

    [Fact]
    public async Task AReporterThatThrows_NeverFailsTheRollback()
    {
        var reporter = new Mock<IGitHubReleaseStatusReporter>();
        reporter.Setup(r => r.ReportStartedAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("boom"));
        reporter.Setup(r => r.ReportFinishedAsync(It.IsAny<Guid>(), It.IsAny<long?>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("boom"));
        var outcome = await Service(reporter: reporter.Object).RollbackAsync(_oldRelease, _userId, CancellationToken.None);
        _provider
            .Setup(p => p.GetStatusAsync(It.IsAny<ProviderCredentials>(), "dep-rollback", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeploymentStatus(DeploymentStatusKind.Success, "https://app.example.com", null));

        await RunJobAsync(outcome.DeploymentTargetId!.Value, reporter.Object);

        Assert.True(outcome.Started);
        reporter.Verify(r => r.ReportStartedAsync(outcome.DeploymentId!.Value, It.IsAny<CancellationToken>()), Times.Once);
        reporter.Verify(r => r.ReportFinishedAsync(outcome.DeploymentId!.Value, It.IsAny<long?>(), It.IsAny<CancellationToken>()), Times.Once);
        await using var read = NewContext();
        Assert.Equal(outcome.DeploymentTargetId, (await read.DeployTargets.SingleAsync(t => t.Id == _targetId)).CurrentReleaseId);
    }

    [Fact]
    public async Task AProjectWithNoGitHubAccess_TellsGitHubNothing_AndStillGoesBack()
    {
        await using (var write = NewContext())
        {
            (await write.Users.SingleAsync(u => u.Id == _userId)).GitHubTokenEncrypted = [];
            await write.SaveChangesAsync();
        }

        var outcome = await Service().RollbackAsync(_oldRelease, _userId, CancellationToken.None);
        _provider
            .Setup(p => p.GetStatusAsync(It.IsAny<ProviderCredentials>(), "dep-rollback", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeploymentStatus(DeploymentStatusKind.Success, "https://app.example.com", null));
        await RunJobAsync(outcome.DeploymentTargetId!.Value);

        Assert.True(outcome.Started);
        _gitHub.VerifyNoOtherCalls();
        Assert.Null(DeploymentJobRunner.ReadGitHubDeploymentId((await NewRowAsync(outcome)).ProvenanceJson));
    }

    private void VerifyDeploymentStatus(string state, Times times) =>
        _gitHub.Verify(g => g.CreateDeploymentStatusAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(),
            state, It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), times);

    private ReleaseRollbackService Service(IDeploymentProvider? provider = null, IGitHubReleaseStatusReporter? reporter = null)
    {
        var factory = new Mock<IProviderFactory>();
        factory.Setup(f => f.GetProvider("coolify")).Returns(provider ?? _provider.Object);
        var managementFactory = new Mock<IProviderManagementFactory>();
        managementFactory.Setup(f => f.GetManagement("coolify")).Returns(_management.Object);
        return new ReleaseRollbackService(
            _db, factory.Object, managementFactory.Object, Tokens(), _encryption, _jobs.Object, _runGate.Object,
            reporter ?? Reporter(_db), NullLogger<ReleaseRollbackService>.Instance);
    }

    /// <summary>The real reporter over a faked GitHub, so what decides "no repository access" is the deploy path's own.</summary>
    private GitHubReleaseStatusReporter Reporter(DeployAIDbContext db) =>
        new(db, _gitHub.Object, _encryption, Microsoft.Extensions.Options.Options.Create(new AppOptions { FrontendUrl = "https://app.deployat.dev" }),
            NullLogger<GitHubReleaseStatusReporter>.Instance);

    private async Task RunJobAsync(Guid deploymentTargetId, IGitHubReleaseStatusReporter? reporter = null)
    {
        var factory = new Mock<IProviderFactory>();
        factory.Setup(f => f.GetProvider("coolify")).Returns(_provider.Object);
        await using var db = NewContext();
        var job = new ReleaseRollbackJob(db, factory.Object, Tokens(), new ReleaseLedger(db), reporter ?? Reporter(db), NullLogger<ReleaseRollbackJob>.Instance)
        {
            PollInterval = TimeSpan.Zero,
            MaxWait = TimeSpan.FromSeconds(3)
        };
        await job.RunAsync(deploymentTargetId, CancellationToken.None);
    }

    private static IProviderCredentialTokenService Tokens()
    {
        var tokens = new Mock<IProviderCredentialTokenService>();
        tokens.Setup(t => t.GetTokenAsync(It.IsAny<ProviderCredential>(), It.IsAny<CancellationToken>())).ReturnsAsync("token");
        return tokens.Object;
    }

    private void Retains(params string[] commits) =>
        _rollback
            .Setup(r => r.ListRetainedImagesAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RetainedReleaseImages(
                RetainedImagesStatus.Read,
                "4.0.0-beta.420",
                commits.Select(c => new RetainedReleaseImage(c, null, c == CurrentSha, "local")).ToList(),
                null));

    private void VerifyNoBuild() =>
        _provider.Verify(p => p.TriggerDeploymentAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()), Times.Never);

    private void VerifyPinnedRebuild()
    {
        _pinning.Verify(p => p.PinCommitAsync(It.IsAny<ProviderCredentials>(), "app-uuid", "main", OldSha, It.IsAny<CancellationToken>()), Times.Once);
        _provider.Verify(p => p.TriggerDeploymentAsync(It.IsAny<ProviderCredentials>(), "app-uuid", "main",
            It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()), Times.Once);
        _jobs.Verify(j => j.Create(
            It.Is<Job>(job => job.Type == typeof(CommitPinReleaseJob) && (Guid)job.Args[0] == _targetId && (string)job.Args[1] == "dep-build"),
            It.IsAny<IState>()), Times.Once);
        _pinning.Verify(p => p.ReleaseCommitPinAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private async Task<DeploymentTarget> NewRowAsync(ReleaseRollbackOutcome outcome)
    {
        await using var read = NewContext();
        return await read.DeploymentTargets.SingleAsync(t => t.Id == outcome.DeploymentTargetId);
    }

    private async Task<List<string>> LinesAsync(Guid deploymentTargetId)
    {
        await using var read = NewContext();
        return (await read.DeploymentLogs.Where(l => l.DeploymentTargetId == deploymentTargetId).ToListAsync())
            .OrderBy(l => l.Sequence)
            .Select(l => l.Line)
            .ToList();
    }

    private static async IAsyncEnumerable<string> Lines(params string[] lines)
    {
        foreach (var line in lines)
        {
            await Task.Yield();
            yield return line;
        }
    }

    private async Task SeedAsync()
    {
        var now = DateTimeOffset.UtcNow;
        _userId = Guid.NewGuid();
        _projectId = Guid.NewGuid();
        _targetId = Guid.NewGuid();
        var credentialId = Guid.NewGuid();
        _db.Users.Add(new User { Id = _userId, GitHubId = 1, GitHubLogin = "tester", GitHubTokenEncrypted = [1], CreatedAt = now, UpdatedAt = now });
        _db.ProviderCredentials.Add(new ProviderCredential { Id = credentialId, UserId = _userId, ProviderName = "coolify", TokenEncrypted = [1], CreatedAt = now });
        _db.Projects.Add(new Project
        {
            Id = _projectId, UserId = _userId, Name = "Demo", GitHubRepoFullName = "tester/demo", DefaultBranch = "main",
            AutoDeployEnabled = true, CreatedAt = now, UpdatedAt = now,
            DeployTargets =
            [
                new DeployTarget
                {
                    Id = _targetId, ProjectId = _projectId, ProviderName = "coolify", CredentialId = credentialId,
                    ProviderProjectId = "app-uuid", ConfigJson = """{"role":"server"}""", CreatedAt = now
                }
            ]
        });
        await _db.SaveChangesAsync();

        _legacyRelease = await AddReleaseAsync(now.AddDays(-3), LegacySha, DeploymentStatuses.Success, stage: null, providerDeploymentId: "dep-legacy");
        _oldRelease = await AddReleaseAsync(now.AddDays(-2), OldSha, DeploymentStatuses.Success, ServiceReleaseStageValues.Replaced, "dep-old",
            snapshot: new Dictionary<string, string> { ["API_KEY"] = "old-secret", ["MODE"] = "old" });
        _currentRelease = await AddReleaseAsync(now.AddDays(-1), CurrentSha, DeploymentStatuses.Success, ServiceReleaseStageValues.Live, "dep-current");
        await AddReleaseAsync(now.AddHours(-12), "ddddddd", DeploymentStatuses.Skipped, ServiceReleaseStageValues.Skipped, null);
        await AddReleaseAsync(now.AddHours(-6), "eeeeeee", DeploymentStatuses.Failed, ServiceReleaseStageValues.Failed, "dep-failed");
        await AddReleaseAsync(now.AddDays(-4), "fffffff", DeploymentStatuses.Success, stage: null, providerDeploymentId: null);

        var target = await _db.DeployTargets.SingleAsync(t => t.Id == _targetId);
        target.CurrentReleaseId = _currentRelease;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
    }

    private async Task<Guid> AddReleaseAsync(
        DateTimeOffset createdAt,
        string sha,
        string status,
        string? stage,
        string? providerDeploymentId,
        Dictionary<string, string>? snapshot = null)
    {
        var deployment = new Deployment
        {
            Id = Guid.NewGuid(), ProjectId = _projectId, Branch = "main", Status = status, CreatedAt = createdAt,
            GitCommitSha = sha, GitCommitMessage = sha == OldSha ? "the old one" : "some change"
        };
        var row = new DeploymentTarget
        {
            Id = Guid.NewGuid(), DeploymentId = deployment.Id, DeployTargetId = _targetId, ProviderName = "coolify",
            Status = status, Stage = stage, ProviderDeploymentId = providerDeploymentId,
            ImageTag = $"app-uuid:{sha[..7]}", SettingsHash = sha == OldSha ? "settings-old" : null, EnvHash = sha == OldSha ? "env-old" : null,
            EnvSnapshotEncrypted = snapshot is null ? null : _encryption.Encrypt(JsonSerializer.Serialize(snapshot))
        };
        deployment.Targets.Add(row);
        _db.Deployments.Add(deployment);
        await _db.SaveChangesAsync();
        return row.Id;
    }

    private DeployAIDbContext NewContext() =>
        new(new DbContextOptionsBuilder<DeployAIDbContext>()
            .UseSqlite(_connection)
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);

    private sealed class PassthroughEncryption : IEncryptionService
    {
        public byte[] Encrypt(string plaintext) => Encoding.UTF8.GetBytes(plaintext);

        public string Decrypt(byte[] ciphertext) => Encoding.UTF8.GetString(ciphertext);
    }
}
