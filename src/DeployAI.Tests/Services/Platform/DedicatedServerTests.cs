using DeployAI.Api.Services.Platform;
using DeployAI.Core.Providers;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Options;
using DeployAI.Tests.Integration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using DeployAI.Tests.Services;
using Moq;

namespace DeployAI.Tests.Services.Platform;

/// <summary>
/// The isolated tier (plan item 6.5, owner decision D-Q): a dedicated server per user, switched on by
/// the operator, built by a job that can stop anywhere and pick up on its next run without buying a
/// second server, and used for that user's new apps only once Coolify has validated it.
/// </summary>
/// <remarks>
/// The create is billable, so the shapes that matter most are the ones that could create twice: a run
/// that lost Coolify's answer, a run that could not list servers, a run racing another. Coolify is a
/// mock of <see cref="IDedicatedServerProvisioning"/>; its HTTP side is in CoolifyDedicatedServerTests.
/// </remarks>
public class DedicatedServerTests
{
    private const string SharedServer = "server-shared";
    private static readonly Guid Operator = Guid.NewGuid();

    private static PlatformOptions Configured(bool dedicated = true) => new()
    {
        CoolifyUrl = "https://coolify.deployat.test",
        CoolifyToken = "operator-token",
        ServerUuid = SharedServer,
        HetznerCloudTokenUuid = dedicated ? "cloud-token-1" : null,
        PrivateKeyUuid = dedicated ? "key-1" : null,
        DedicatedServerType = dedicated ? "cx22" : null,
        DedicatedLocation = dedicated ? "nbg1" : null,
        DedicatedImageId = dedicated ? "161547269" : null,
        DedicatedFirewallIds = dedicated ? "42, 43" : null,
        OperatorUserIds = Operator.ToString(),
    };

    private static DeployAIDbContext Db()
    {
        var builder = new DbContextOptionsBuilder<DeployAIDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString());
        DeployAIWebApplicationFactory.IgnoreOneProviderPerHost(builder);
        return new DeployAIDbContext(builder.Options);
    }

    private static async Task<Guid> UserAsync(DeployAIDbContext db)
    {
        var id = Guid.NewGuid();
        db.Users.Add(new User { Id = id, GitHubId = Random.Shared.NextInt64(1, long.MaxValue), GitHubLogin = $"u-{id:N}", CreatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
        return id;
    }

    private static DedicatedServerService Service(DeployAIDbContext db, TimeProvider? clock = null, PlatformOptions? options = null) =>
        new(db, Microsoft.Extensions.Options.Options.Create(options ?? Configured()), clock ?? TimeProvider.System);

    private static DedicatedServerProvisioningJob Job(
        DeployAIDbContext db, Mock<IDedicatedServerProvisioning> servers, TimeProvider? clock = null, PlatformOptions? options = null) =>
        new(db, servers.Object, Microsoft.Extensions.Options.Options.Create(options ?? Configured()), clock ?? TimeProvider.System,
            NullLogger<DedicatedServerProvisioningJob>.Instance);

    private static Mock<IDedicatedServerProvisioning> Coolify(
        DedicatedServerLookup? lookup = null,
        DedicatedServerCreateResult? create = null,
        DedicatedServerCheck? check = null)
    {
        var servers = new Mock<IDedicatedServerProvisioning>(MockBehavior.Strict);
        servers.Setup(s => s.FindServerByNameAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(lookup ?? new DedicatedServerLookup(true, null, "none"));
        servers.Setup(s => s.CreateHetznerServerAsync(It.IsAny<ProviderCredentials>(), It.IsAny<DedicatedServerRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(create ?? new DedicatedServerCreateResult(DedicatedServerCreateOutcome.Created, "srv-dedicated", "created"));
        servers.Setup(s => s.CheckServerAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(check ?? new DedicatedServerCheck(DedicatedServerReadiness.NotYet, "validating"));
        return servers;
    }

    private static Task<DedicatedServer> RowAsync(DeployAIDbContext db, Guid userId) =>
        db.DedicatedServers.AsNoTracking().SingleAsync(s => s.UserId == userId);

    // ---- Switching on

    [Fact]
    public async Task SwitchingOn_RecordsARequest_UnderTheUsersFixedName()
    {
        await using var db = Db();
        var user = await UserAsync(db);

        var row = await Service(db).SwitchOnAsync(user, Operator, CancellationToken.None);

        Assert.Equal(DedicatedServerState.Requested, row.State);
        Assert.Equal(DedicatedServerService.ServerNameFor(user), row.ServerName);
        Assert.Equal(Operator, row.RequestedBy);
        Assert.Null(row.ServerUuid);
    }

    [Fact]
    public async Task SwitchingOnTwice_KeepsOneRow_AndChangesNothing()
    {
        await using var db = Db();
        var user = await UserAsync(db);
        var service = Service(db);

        var first = await service.SwitchOnAsync(user, Operator, CancellationToken.None);
        var second = await service.SwitchOnAsync(user, Guid.NewGuid(), CancellationToken.None);

        Assert.Equal(first.Id, second.Id);
        Assert.Equal(Operator, second.RequestedBy);
        Assert.Equal(1, await db.DedicatedServers.CountAsync());
    }

    [Fact]
    public async Task SwitchingOnAFailedServer_Resumes_KeepingTheServerCoolifyAlreadyMade()
    {
        await using var db = Db();
        var user = await UserAsync(db);
        db.DedicatedServers.Add(new DedicatedServer
        {
            Id = Guid.NewGuid(), UserId = user, ServerName = DedicatedServerService.ServerNameFor(user),
            State = DedicatedServerState.Failed, ServerUuid = "srv-dedicated", FailureReason = "not validated in 30 minutes",
            RequestedBy = Operator, RequestedAt = DateTimeOffset.UtcNow.AddHours(-2),
        });
        await db.SaveChangesAsync();

        var row = await Service(db).SwitchOnAsync(user, Operator, CancellationToken.None);

        // Back to waiting on the server it already has, never to buying another.
        Assert.Equal(DedicatedServerState.Provisioning, row.State);
        Assert.Equal("srv-dedicated", row.ServerUuid);
        Assert.Null(row.FailureReason);
        Assert.NotNull(row.ProvisioningStartedAt);
    }

    [Fact]
    public async Task SwitchingOnAFailedServerThatHasNone_StartsAgainFromRequested()
    {
        await using var db = Db();
        var user = await UserAsync(db);
        db.DedicatedServers.Add(new DedicatedServer
        {
            Id = Guid.NewGuid(), UserId = user, ServerName = DedicatedServerService.ServerNameFor(user),
            State = DedicatedServerState.Failed, FailureReason = "Coolify refused", RequestedBy = Operator, RequestedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();

        var row = await Service(db).SwitchOnAsync(user, Operator, CancellationToken.None);

        Assert.Equal(DedicatedServerState.Requested, row.State);
        Assert.Null(row.FailureReason);
    }

    // ---- Provisioning

    [Fact]
    public async Task ARequest_CreatesTheServer_WithTheOperatorsStoredIds_AndTheHardeningCloudInit()
    {
        await using var db = Db();
        var user = await UserAsync(db);
        await Service(db).SwitchOnAsync(user, Operator, CancellationToken.None);
        DedicatedServerRequest? sent = null;
        var coolify = Coolify();
        coolify.Setup(s => s.CreateHetznerServerAsync(It.IsAny<ProviderCredentials>(), It.IsAny<DedicatedServerRequest>(), It.IsAny<CancellationToken>()))
            .Callback<ProviderCredentials, DedicatedServerRequest, CancellationToken>((_, r, _) => sent = r)
            .ReturnsAsync(new DedicatedServerCreateResult(DedicatedServerCreateOutcome.Created, "srv-dedicated", "created"));

        await Job(db, coolify).RunAsync(CancellationToken.None);

        var row = await RowAsync(db, user);
        Assert.Equal(DedicatedServerState.Provisioning, row.State);
        Assert.Equal("srv-dedicated", row.ServerUuid);
        Assert.NotNull(row.ProvisioningStartedAt);
        Assert.NotNull(sent);
        Assert.Equal(DedicatedServerService.ServerNameFor(user), sent!.Name);
        Assert.Equal("cloud-token-1", sent.CloudProviderTokenUuid);
        Assert.Equal("key-1", sent.PrivateKeyUuid);
        Assert.Equal("cx22", sent.ServerType);
        Assert.Equal("nbg1", sent.Location);
        Assert.Equal(161547269, sent.ImageId);
        Assert.Equal([42L, 43L], sent.FirewallIds);
        Assert.Equal(DedicatedServerCloudInit.Script, sent.CloudInitScript);
    }

    /// <summary>
    /// A run that created the server and then lost Coolify's answer (or crashed before saving) must not
    /// buy a second one: the next run finds it by its name and carries on with it.
    /// </summary>
    [Fact]
    public async Task ARequestWhoseServerAlreadyExistsByName_AdoptsIt_AndCreatesNothing()
    {
        await using var db = Db();
        var user = await UserAsync(db);
        await Service(db).SwitchOnAsync(user, Operator, CancellationToken.None);
        var coolify = Coolify(lookup: new DedicatedServerLookup(true, "srv-earlier", "found"));

        await Job(db, coolify).RunAsync(CancellationToken.None);

        var row = await RowAsync(db, user);
        Assert.Equal(DedicatedServerState.Provisioning, row.State);
        Assert.Equal("srv-earlier", row.ServerUuid);
        coolify.Verify(s => s.CreateHetznerServerAsync(It.IsAny<ProviderCredentials>(), It.IsAny<DedicatedServerRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        coolify.Verify(s => s.FindServerByNameAsync(It.IsAny<ProviderCredentials>(), DedicatedServerService.ServerNameFor(user), It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>"Could not look" is not "there is none": creating on it is how a second server gets bought.</summary>
    [Fact]
    public async Task ARequestWhoseLookupCouldNotLook_CreatesNothing_AndWaitsForTheNextRun()
    {
        await using var db = Db();
        var user = await UserAsync(db);
        await Service(db).SwitchOnAsync(user, Operator, CancellationToken.None);
        var coolify = Coolify(lookup: new DedicatedServerLookup(false, null, "Coolify answered 502"));

        await Job(db, coolify).RunAsync(CancellationToken.None);

        var row = await RowAsync(db, user);
        Assert.Equal(DedicatedServerState.Requested, row.State);
        Assert.Contains("502", row.LastNote);
        coolify.Verify(s => s.CreateHetznerServerAsync(It.IsAny<ProviderCredentials>(), It.IsAny<DedicatedServerRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ACreateCoolifyRefuses_Fails_WithCoolifysReason()
    {
        await using var db = Db();
        var user = await UserAsync(db);
        await Service(db).SwitchOnAsync(user, Operator, CancellationToken.None);
        var coolify = Coolify(create: new DedicatedServerCreateResult(DedicatedServerCreateOutcome.Refused, null, "server_type: The selected server type is invalid."));

        await Job(db, coolify).RunAsync(CancellationToken.None);

        var row = await RowAsync(db, user);
        Assert.Equal(DedicatedServerState.Failed, row.State);
        Assert.Contains("server_type", row.FailureReason);
    }

    /// <summary>
    /// A 5xx or a lost answer from <c>POST servers/hetzner</c> can come after Hetzner made the VM and before
    /// Coolify recorded it. The name lookup only asks Coolify, so it cannot find that orphan, and the next
    /// run used to buy a second server (review of 6.5). An ambiguous create now stops for the operator, who
    /// checks Hetzner and retries by switching it on again.
    /// </summary>
    [Fact]
    public async Task ACreateWithNoVerdict_StopsForTheOperator_AndTheNextRunCreatesNothing()
    {
        await using var db = Db();
        var user = await UserAsync(db);
        await Service(db).SwitchOnAsync(user, Operator, CancellationToken.None);
        var coolify = Coolify(create: new DedicatedServerCreateResult(DedicatedServerCreateOutcome.Unreachable, null, "Coolify answered 502"));

        await Job(db, coolify).RunAsync(CancellationToken.None);
        await Job(db, coolify).RunAsync(CancellationToken.None);

        var row = await RowAsync(db, user);
        Assert.Equal(DedicatedServerState.Failed, row.State);
        Assert.Contains("502", row.FailureReason);
        Assert.Contains(row.ServerName, row.FailureReason);
        Assert.Contains("Hetzner", row.FailureReason);
        coolify.Verify(s => s.CreateHetznerServerAsync(It.IsAny<ProviderCredentials>(), It.IsAny<DedicatedServerRequest>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AfterAnAmbiguousCreate_SwitchingOnAgain_IsTheOperatorsExplicitRetry()
    {
        await using var db = Db();
        var user = await UserAsync(db);
        await Service(db).SwitchOnAsync(user, Operator, CancellationToken.None);
        await Job(db, Coolify(create: new DedicatedServerCreateResult(DedicatedServerCreateOutcome.Unreachable, null, "timed out")))
            .RunAsync(CancellationToken.None);

        await Service(db).SwitchOnAsync(user, Operator, CancellationToken.None);
        var coolify = Coolify();
        await Job(db, coolify).RunAsync(CancellationToken.None);

        var row = await RowAsync(db, user);
        Assert.Equal(DedicatedServerState.Provisioning, row.State);
        coolify.Verify(s => s.FindServerByNameAsync(It.IsAny<ProviderCredentials>(), row.ServerName, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AServerCoolifyValidated_IsReady()
    {
        await using var db = Db();
        var user = await UserAsync(db);
        await Service(db).SwitchOnAsync(user, Operator, CancellationToken.None);
        var coolify = Coolify(check: new DedicatedServerCheck(DedicatedServerReadiness.Usable, "usable"));

        // One run creates and checks; a server Coolify validated instantly is ready at once.
        await Job(db, coolify).RunAsync(CancellationToken.None);

        var row = await RowAsync(db, user);
        Assert.Equal(DedicatedServerState.Ready, row.State);
        Assert.NotNull(row.ReadyAt);
    }

    [Fact]
    public async Task AServerStillValidating_StaysProvisioning_UntilTheDeadline_ThenFails()
    {
        await using var db = Db();
        var user = await UserAsync(db);
        var clock = new ManualTimeProvider();
        await Service(db, clock).SwitchOnAsync(user, Operator, CancellationToken.None);
        var coolify = Coolify();

        await Job(db, coolify, clock).RunAsync(CancellationToken.None);
        clock.Advance(TimeSpan.FromMinutes(10));
        await Job(db, coolify, clock).RunAsync(CancellationToken.None);
        Assert.Equal(DedicatedServerState.Provisioning, (await RowAsync(db, user)).State);

        clock.Advance(DedicatedServerProvisioningJob.ProvisioningDeadline);
        await Job(db, coolify, clock).RunAsync(CancellationToken.None);

        var row = await RowAsync(db, user);
        Assert.Equal(DedicatedServerState.Failed, row.State);
        Assert.Contains("srv-dedicated", row.FailureReason);
        // Kept, so switching on again waits on this server rather than buying another.
        Assert.Equal("srv-dedicated", row.ServerUuid);
        coolify.Verify(s => s.CreateHetznerServerAsync(It.IsAny<ProviderCredentials>(), It.IsAny<DedicatedServerRequest>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>An unreachable Coolify says nothing about the server, and does not spend the deadline into a failure on its own.</summary>
    [Fact]
    public async Task AnUnreachableCoolify_WhileProvisioning_KeepsWaiting()
    {
        await using var db = Db();
        var user = await UserAsync(db);
        await Service(db).SwitchOnAsync(user, Operator, CancellationToken.None);
        var coolify = Coolify(check: new DedicatedServerCheck(DedicatedServerReadiness.Unreachable, "could not reach Coolify"));

        await Job(db, coolify).RunAsync(CancellationToken.None);

        var row = await RowAsync(db, user);
        Assert.Equal(DedicatedServerState.Provisioning, row.State);
        Assert.Contains("could not reach Coolify", row.LastNote);
    }

    [Fact]
    public async Task AServerCoolifyNoLongerHas_Fails_AndForgetsIt()
    {
        await using var db = Db();
        var user = await UserAsync(db);
        await Service(db).SwitchOnAsync(user, Operator, CancellationToken.None);
        var coolify = Coolify(check: new DedicatedServerCheck(DedicatedServerReadiness.Missing, "Coolify has no server srv-dedicated"));

        await Job(db, coolify).RunAsync(CancellationToken.None);

        var row = await RowAsync(db, user);
        Assert.Equal(DedicatedServerState.Failed, row.State);
        Assert.Null(row.ServerUuid);
        Assert.Contains("no longer", row.FailureReason);
    }

    [Fact]
    public async Task AReadyServer_IsLeftAlone_SoRunningAgainCallsNothing()
    {
        await using var db = Db();
        var user = await UserAsync(db);
        await Service(db).SwitchOnAsync(user, Operator, CancellationToken.None);
        await Job(db, Coolify(check: new DedicatedServerCheck(DedicatedServerReadiness.Usable, "usable"))).RunAsync(CancellationToken.None);
        var again = Coolify();

        await Job(db, again).RunAsync(CancellationToken.None);

        again.VerifyNoOtherCalls();
        Assert.Equal(DedicatedServerState.Ready, (await RowAsync(db, user)).State);
    }

    [Fact]
    public async Task WithDedicatedServersNotConfigured_NothingIsCreated_AndTheRequestSaysWhy()
    {
        await using var db = Db();
        var user = await UserAsync(db);
        await Service(db).SwitchOnAsync(user, Operator, CancellationToken.None);
        var coolify = Coolify();

        await Job(db, coolify, options: Configured(dedicated: false)).RunAsync(CancellationToken.None);

        coolify.VerifyNoOtherCalls();
        var row = await RowAsync(db, user);
        Assert.Equal(DedicatedServerState.Requested, row.State);
        Assert.Contains("Platform__HetznerCloudTokenUuid", row.LastNote);
    }

    [Fact]
    public async Task OneUsersFailure_DoesNotStopAnotherUsersServer()
    {
        await using var db = Db();
        var first = await UserAsync(db);
        var second = await UserAsync(db);
        var service = Service(db);
        await service.SwitchOnAsync(first, Operator, CancellationToken.None);
        await service.SwitchOnAsync(second, Operator, CancellationToken.None);
        var coolify = Coolify();
        coolify.Setup(s => s.FindServerByNameAsync(It.IsAny<ProviderCredentials>(), DedicatedServerService.ServerNameFor(first), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("boom"));

        await Job(db, coolify).RunAsync(CancellationToken.None);

        Assert.Equal(DedicatedServerState.Requested, (await RowAsync(db, first)).State);
        Assert.Equal(DedicatedServerState.Provisioning, (await RowAsync(db, second)).State);
    }

    // ---- Placement

    [Fact]
    public async Task Placement_IsTheSharedServer_UntilTheDedicatedOneIsReady_ThenTheDedicatedOne()
    {
        await using var db = Db();
        var user = await UserAsync(db);
        var service = Service(db);

        Assert.Equal(new PlatformPlacement(SharedServer, false), await service.PlaceAsync(user, CancellationToken.None));

        await service.SwitchOnAsync(user, Operator, CancellationToken.None);
        await Job(db, Coolify()).RunAsync(CancellationToken.None);
        Assert.Equal(new PlatformPlacement(SharedServer, false), await service.PlaceAsync(user, CancellationToken.None));

        await Job(db, Coolify(check: new DedicatedServerCheck(DedicatedServerReadiness.Usable, "usable"))).RunAsync(CancellationToken.None);
        Assert.Equal(new PlatformPlacement("srv-dedicated", true), await Service(db).PlaceAsync(user, CancellationToken.None));
    }

    [Fact]
    public async Task Placement_OfAnotherUsersReadyServer_IsNeverThisUsers()
    {
        await using var db = Db();
        var owner = await UserAsync(db);
        var other = await UserAsync(db);
        db.DedicatedServers.Add(new DedicatedServer
        {
            Id = Guid.NewGuid(), UserId = owner, ServerName = DedicatedServerService.ServerNameFor(owner),
            State = DedicatedServerState.Ready, ServerUuid = "srv-owner", RequestedBy = Operator, RequestedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();

        Assert.Equal(new PlatformPlacement(SharedServer, false), await Service(db).PlaceAsync(other, CancellationToken.None));
    }

    // ---- Cloud-init

    [Fact]
    public void TheCloudInit_HardensSsh_ButKeepsTheKeyLoginCoolifyNeeds()
    {
        var script = DedicatedServerCloudInit.Script;

        Assert.StartsWith("#cloud-config", script);
        Assert.Contains("PasswordAuthentication no", script);
        // Coolify reaches the server as root with its key (docs/research/coolify-api.md §6); "no" would cut it off.
        Assert.Contains("PermitRootLogin prohibit-password", script);
        Assert.DoesNotContain("PermitRootLogin no", script);
        Assert.Contains("unattended-upgrades", script);
        Assert.Contains("fail2ban", script);
    }

    // ---- Options

    [Fact]
    public void DedicatedKeys_AllSet_TurnTheTierOn()
    {
        var options = Configured();

        Assert.True(options.DedicatedEnabled);
        Assert.Empty(options.MissingDedicatedKeys());
        Assert.Equal(161547269, options.ImageId());
        Assert.Equal([42L, 43L], options.FirewallIds());
        Assert.True(new PlatformOptionsValidator().Validate(null, options).Succeeded);
    }

    [Fact]
    public void DedicatedKeys_PartlySet_FailStartup_NamingWhatIsMissing()
    {
        var options = Configured();
        options.PrivateKeyUuid = null;
        options.DedicatedLocation = " ";

        var result = new PlatformOptionsValidator().Validate(null, options);

        Assert.False(options.DedicatedEnabled);
        Assert.Equal(["Platform__PrivateKeyUuid", "Platform__DedicatedLocation"], options.MissingDedicatedKeys());
        Assert.True(result.Failed);
        Assert.Contains("Platform__PrivateKeyUuid", result.FailureMessage);
    }

    [Fact]
    public void DedicatedKeys_NoneSet_IsOff_AndValid()
    {
        var options = Configured(dedicated: false);

        Assert.False(options.DedicatedEnabled);
        Assert.True(new PlatformOptionsValidator().Validate(null, options).Succeeded);
    }

    [Theory]
    [InlineData("ubuntu-24.04", null)]
    [InlineData("161547269", "x")]
    public void AnImageOrFirewallIdThatIsNotANumber_FailsStartup(string image, string? firewalls)
    {
        var options = Configured();
        options.DedicatedImageId = image;
        options.DedicatedFirewallIds = firewalls;

        var result = new PlatformOptionsValidator().Validate(null, options);

        Assert.True(result.Failed);
    }

    [Fact]
    public void Operators_AreExactlyTheListedUserIds()
    {
        var other = Guid.NewGuid();
        var options = Configured();
        options.OperatorUserIds = $" {Operator} , {other}";

        Assert.True(options.IsOperator(Operator));
        Assert.True(options.IsOperator(other));
        Assert.False(options.IsOperator(Guid.NewGuid()));
        Assert.False(options.IsOperator(null));
        Assert.False(new PlatformOptions().IsOperator(Operator));
    }

    [Fact]
    public void AnOperatorListThatIsNotUserIds_FailsStartup()
    {
        var options = Configured();
        options.OperatorUserIds = "me@example.com";

        Assert.True(new PlatformOptionsValidator().Validate(null, options).Failed);
    }
}
