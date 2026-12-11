using DeployAI.Api.Services.Platform;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Options;
using DeployAI.Tests.Integration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace DeployAI.Tests.Services.Platform;

/// <summary>
/// What keeps one tenant out of another's resources on DeployAt's shared Coolify (plan item 6.1), below
/// the endpoints: the ownership record, the shape of the user's project name, the status read a request
/// makes, and the deploy-log line that would otherwise name the operator's host.
/// </summary>
public class PlatformIsolationTests
{
    private const string OperatorUrl = "https://coolify.deployat.test:8443";
    private const string OperatorToken = "operator-secret-token";

    private static PlatformOptions Configured() =>
        new() { CoolifyUrl = OperatorUrl, CoolifyToken = OperatorToken, ServerUuid = "server-platform", GithubAppUuid = "gh-deployat" };

    private static DeployAIDbContext Db()
    {
        var builder = new DbContextOptionsBuilder<DeployAIDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString());
        DeployAIWebApplicationFactory.IgnoreOneProviderPerHost(builder);
        return new DeployAIDbContext(builder.Options);
    }

    private static PlatformConnectionService Connections(DeployAIDbContext db, IPlatformStatus status) =>
        new(db, status, Options.Create(Configured()), TimeProvider.System);

    private static Mock<IPlatformStatus> Healthy()
    {
        var status = new Mock<IPlatformStatus>();
        var report = new PlatformStatusReport(PlatformHealth.Healthy, DateTimeOffset.UtcNow, "ok");
        status.SetupGet(s => s.Current).Returns(report);
        status.Setup(s => s.Snapshot()).Returns(report);
        status.Setup(s => s.EnsureCheckedAsync(It.IsAny<CancellationToken>())).ReturnsAsync(report);
        return status;
    }

    /// <summary>
    /// Recording a uuid already recorded for someone else used to return quietly, and the caller then
    /// went on as if the app were the new user's. It is the one case that must never pass silently.
    /// </summary>
    [Fact]
    public async Task RecordingAnAppAlreadyRecordedForAnotherUser_Throws()
    {
        await using var db = Db();
        var tenantA = Guid.NewGuid();
        db.PlatformApplications.Add(new PlatformApplication
        {
            Id = Guid.NewGuid(), UserId = tenantA, ApplicationUuid = "app-shared", CreatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<DeployAIException>(() =>
            Connections(db, Healthy().Object).RecordApplicationAsync(Guid.NewGuid(), "app-shared", CancellationToken.None));

        Assert.Equal(PlatformErrorCodes.NotFound, ex.ErrorCode);
    }

    [Fact]
    public async Task RecordingTheSameAppTwiceForItsOwner_IsANoOp()
    {
        await using var db = Db();
        var owner = Guid.NewGuid();
        var connections = Connections(db, Healthy().Object);

        await connections.RecordApplicationAsync(owner, "app-mine", CancellationToken.None);
        await connections.RecordApplicationAsync(owner, "app-mine", CancellationToken.None);

        Assert.Equal(1, await db.PlatformApplications.CountAsync());
    }

    [Fact]
    public void TheUsersProjectName_IsCapped_AndStillEndsWithTheUsersSuffix()
    {
        var userId = Guid.NewGuid();
        var connections = Connections(Db(), Healthy().Object);

        var name = connections.ScopedProjectName(userId, new string('a', 300), "fallback");

        Assert.True(name.Length <= PlatformConnectionService.MaxProjectNameLength, $"{name.Length} characters");
        Assert.EndsWith($"-u{userId.ToString("N")[..12]}", name);
    }

    /// <summary>
    /// A user's own connection that happens to be called "DeployAt's servers" shares the (user, provider,
    /// label) unique index with the platform row; with the same stored label the platform row could never
    /// be written for that user.
    /// </summary>
    [Fact]
    public async Task ThePlatformRow_IsStoredUnderALabelNoUserConnectionCanHave()
    {
        await using var db = Db();
        var userId = Guid.NewGuid();

        var row = await Connections(db, Healthy().Object).EnsureConnectionAsync(userId, CancellationToken.None);

        Assert.NotNull(row);
        Assert.NotEqual(PlatformConnectionService.ConnectionLabel, row!.Label);
        Assert.True(PlatformConnectionService.IsReservedLabel(row.Label));
        Assert.True(PlatformConnectionService.IsReservedLabel(PlatformConnectionService.ConnectionLabel));
        Assert.False(PlatformConnectionService.IsReservedLabel("Mine"));
    }

    /// <summary>
    /// GET /api/credentials used to await the write probe, with the request's own token: a slow Coolify
    /// held the wizard, and a user navigating away cancelled the probe between creating its project and
    /// deleting it, leaving a deployat-write-check project behind on the operator's Coolify.
    /// </summary>
    [Fact]
    public async Task AReadOfTheStatus_DoesNotWaitForTheProbe_AndTheProbeIsNeverGivenTheRequestsToken()
    {
        var never = new TaskCompletionSource<WriteAccessProbeResult>();
        var probeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken probeToken = default;
        var probe = new Mock<IProviderWriteAccessProbe>();
        probe.Setup(p => p.ProveWriteAccessAsync(It.IsAny<ProviderCredentials>(), It.IsAny<CancellationToken>()))
            .Callback((ProviderCredentials _, CancellationToken token) => { probeToken = token; probeStarted.TrySetResult(); })
            .Returns(never.Task);
        var status = new PlatformStatusService(
            Options.Create(Configured()), probe.Object, Mock.Of<IGithubAppSourceReader>(), TimeProvider.System, NullLogger<PlatformStatusService>.Instance);
        await using var db = Db();

        using var request = new CancellationTokenSource();
        var connection = Connections(db, status).EnsureConnectionAsync(Guid.NewGuid(), request.Token);
        var finished = await Task.WhenAny(connection, Task.Delay(TimeSpan.FromSeconds(5)));

        Assert.Same(connection, finished);
        Assert.Null(await connection);
        // The probe runs in the background; since 6.7 it starts after the GitHub App check, so wait for
        // it to begin rather than racing it.
        Assert.Same(probeStarted.Task, await Task.WhenAny(probeStarted.Task, Task.Delay(TimeSpan.FromSeconds(5))));
        Assert.Equal(PlatformHealth.Unchecked, status.Snapshot().Health);
        probe.Verify(p => p.ProveWriteAccessAsync(It.IsAny<ProviderCredentials>(), It.IsAny<CancellationToken>()), Times.Once);
        Assert.False(probeToken.CanBeCanceled);

        // A second read while the first probe is still out does not start another.
        status.Snapshot();
        probe.Verify(p => p.ProveWriteAccessAsync(It.IsAny<ProviderCredentials>(), It.IsAny<CancellationToken>()), Times.Once);
        never.SetResult(new WriteAccessProbeResult(WriteAccessOutcome.Writable, "ok"));
    }

    /// <summary>
    /// A deploy log line is user-visible, and an <c>HttpRequestException</c> from the operator's Coolify
    /// names its host and port ("No such host is known. (coolify.deployat.test:8443)").
    /// </summary>
    [Theory]
    [InlineData("Publishing failed before the build started: No such host is known. (coolify.deployat.test:8443)")]
    [InlineData("Could not point this app at main (Connection refused (https://coolify.deployat.test:8443/api/v1/applications/x)).")]
    [InlineData("Coolify said: invalid token operator-secret-token")]
    [InlineData("COOLIFY.DEPLOYAT.TEST refused the connection")]
    public void ADeployLogLine_NeverNamesTheOperatorsHostOrToken(string line)
    {
        var redacted = new PlatformSecretRedactor(Options.Create(Configured())).Redact(line);

        Assert.DoesNotContain("coolify.deployat.test", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(OperatorToken, redacted);
        Assert.Contains("DeployAt's servers", redacted);
    }

    [Fact]
    public void WithPlatformModeOff_ALogLineIsUnchanged()
    {
        const string line = "No such host is known. (coolify.example.com:443)";

        Assert.Equal(line, new PlatformSecretRedactor(Options.Create(new PlatformOptions())).Redact(line));
    }

    /// <summary>
    /// Review finding 5: only the wizard's create recorded what it made. The two-app switch, workers,
    /// previews and databases bind resources DeployAt creates on the user's connection, and each of
    /// those goes through this one recorder.
    /// </summary>
    [Fact]
    public async Task WhatDeployAtCreatesOnAPlatformConnection_IsRecordedForItsOwner_AndNothingForAnOwnConnection()
    {
        await using var db = Db();
        var owner = Guid.NewGuid();
        var platform = new ProviderCredential
        {
            Id = Guid.NewGuid(), UserId = owner, ProviderName = ProviderNameValues.Coolify, Label = "p",
            IsPlatform = true, TokenEncrypted = [], CreatedAt = DateTimeOffset.UtcNow,
        };
        var own = new ProviderCredential
        {
            Id = Guid.NewGuid(), UserId = owner, ProviderName = ProviderNameValues.Coolify, Label = "own",
            TokenEncrypted = [1], CreatedAt = DateTimeOffset.UtcNow,
        };
        db.ProviderCredentials.AddRange(platform, own);
        await db.SaveChangesAsync();

        await PlatformOwnership.RecordIfPlatformAsync(db, platform.Id, "db-made", CancellationToken.None);
        await PlatformOwnership.RecordIfPlatformAsync(db, platform.Id, "db-made", CancellationToken.None);
        await PlatformOwnership.RecordIfPlatformAsync(db, own.Id, "app-on-own-coolify", CancellationToken.None);
        await db.SaveChangesAsync();

        var recorded = Assert.Single(await db.PlatformApplications.ToListAsync());
        Assert.Equal(owner, recorded.UserId);
        Assert.Equal("db-made", recorded.ApplicationUuid);
    }

    [Fact]
    public async Task TheRecorder_RefusesAUuidAnotherTenantAlreadyOwns()
    {
        await using var db = Db();
        var platform = new ProviderCredential
        {
            Id = Guid.NewGuid(), UserId = Guid.NewGuid(), ProviderName = ProviderNameValues.Coolify, Label = "p",
            IsPlatform = true, TokenEncrypted = [], CreatedAt = DateTimeOffset.UtcNow,
        };
        db.ProviderCredentials.Add(platform);
        db.PlatformApplications.Add(new PlatformApplication
        {
            Id = Guid.NewGuid(), UserId = Guid.NewGuid(), ApplicationUuid = "db-theirs", CreatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();

        await Assert.ThrowsAsync<DeployAIException>(() =>
            PlatformOwnership.RecordIfPlatformAsync(db, platform.Id, "db-theirs", CancellationToken.None));
    }
}
