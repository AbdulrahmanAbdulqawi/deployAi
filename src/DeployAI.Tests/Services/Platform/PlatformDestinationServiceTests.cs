using System.Text;
using DeployAI.Api.Services;
using DeployAI.Api.Services.Platform;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Options;
using DeployAI.Infrastructure.Railway;
using DeployAI.Tests.Integration;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Moq;

namespace DeployAI.Tests.Services.Platform;

/// <summary>
/// Plan item 6.2 (owner decision D-Q): each user of DeployAt's shared server has a Docker network of
/// their own, made when first needed, stored on their platform connection, and checked again on every
/// deploy so one deleted by hand comes back and an app made before 6.2 is named rather than ignored.
/// </summary>
public class PlatformDestinationServiceTests
{
    private const string OperatorUrl = "https://coolify.deployat.test";
    private const string OperatorToken = "operator-token";
    private const string PlatformServer = "server-platform";

    private sealed class PassthroughEncryption : IEncryptionService
    {
        public byte[] Encrypt(string plainText) => Encoding.UTF8.GetBytes(plainText);
        public string Decrypt(byte[] cipherText) => Encoding.UTF8.GetString(cipherText);
    }

    private static readonly PlatformOptions Configured =
        new() { CoolifyUrl = OperatorUrl, CoolifyToken = OperatorToken, ServerUuid = PlatformServer };

    private static DeployAIDbContext Db()
    {
        var builder = new DbContextOptionsBuilder<DeployAIDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString());
        DeployAIWebApplicationFactory.IgnoreOneProviderPerHost(builder);
        return new DeployAIDbContext(builder.Options);
    }

    private static async Task<ProviderCredential> PlatformRowAsync(DeployAIDbContext db, string? destination = null)
    {
        var row = new ProviderCredential
        {
            Id = Guid.NewGuid(),
            UserId = Guid.NewGuid(),
            ProviderName = ProviderNameValues.Coolify,
            IsPlatform = true,
            TokenEncrypted = [],
            Label = PlatformConnectionService.StoredLabel,
            PlatformDestinationUuid = destination,
        };
        db.ProviderCredentials.Add(row);
        await db.SaveChangesAsync();
        return row;
    }

    private static ProviderCredential OwnRow() => new()
    {
        Id = Guid.NewGuid(),
        UserId = Guid.NewGuid(),
        ProviderName = ProviderNameValues.Coolify,
        TokenEncrypted = Encoding.UTF8.GetBytes(CoolifyCredentialStorage.Serialize("https://mine.example.com", "my-token")),
    };

    private static PlatformDestinationService Service(DeployAIDbContext db, Mock<IProviderNetworkDestinations> destinations) =>
        new(db, destinations.Object, Microsoft.Extensions.Options.Options.Create(Configured));

    private static bool IsOperator(ProviderCredentials credentials)
    {
        var parsed = CoolifyCredentialStorage.TryParse(credentials.Token);
        return parsed is { InstanceUrl: OperatorUrl, ApiToken: OperatorToken, Shared: true };
    }

    [Fact]
    public void TheUsersNetwork_IsNamedWithTheSameSuffixAsTheirCoolifyProjects()
    {
        var userId = Guid.NewGuid();
        var project = new PlatformConnectionService(Db(), Mock.Of<IPlatformStatus>(),
                Microsoft.Extensions.Options.Options.Create(Configured), TimeProvider.System)
            .ScopedProjectName(userId, "shop", "shop");

        Assert.Equal("deployat" + project[^14..], PlatformDestinationService.NetworkNameFor(userId));
    }

    [Fact]
    public async Task Ensure_MakesTheUsersNetworkOnThePlatformServer_AndStoresItOnTheirConnection()
    {
        await using var db = Db();
        var row = await PlatformRowAsync(db);
        var destinations = new Mock<IProviderNetworkDestinations>();
        destinations.Setup(d => d.EnsureDestinationAsync(
                It.Is<ProviderCredentials>(c => IsOperator(c)),
                PlatformServer,
                PlatformDestinationService.NetworkNameFor(row.UserId),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProviderDestination("dest-u1", PlatformDestinationService.NetworkNameFor(row.UserId), Created: true));

        var uuid = await Service(db, destinations).EnsureAsync(row, CancellationToken.None);

        Assert.Equal("dest-u1", uuid);
        db.ChangeTracker.Clear();
        Assert.Equal("dest-u1", (await db.ProviderCredentials.SingleAsync(c => c.Id == row.Id)).PlatformDestinationUuid);
    }

    /// <summary>"A fix has to reach the resources that already exist": a stored id is a cache, not the answer.</summary>
    [Fact]
    public async Task Ensure_ReplacesAStoredDestinationThatWasDeletedAndMadeAgain()
    {
        await using var db = Db();
        var row = await PlatformRowAsync(db, destination: "dest-deleted");
        var destinations = new Mock<IProviderNetworkDestinations>();
        destinations.Setup(d => d.EnsureDestinationAsync(It.IsAny<ProviderCredentials>(), PlatformServer, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProviderDestination("dest-remade", PlatformDestinationService.NetworkNameFor(row.UserId), Created: true));

        var uuid = await Service(db, destinations).EnsureAsync(row, CancellationToken.None);

        Assert.Equal("dest-remade", uuid);
        db.ChangeTracker.Clear();
        Assert.Equal("dest-remade", (await db.ProviderCredentials.SingleAsync(c => c.Id == row.Id)).PlatformDestinationUuid);
    }

    [Fact]
    public async Task Ensure_OnAUsersOwnCoolify_DoesNothing()
    {
        await using var db = Db();
        var destinations = new Mock<IProviderNetworkDestinations>(MockBehavior.Strict);

        Assert.Null(await Service(db, destinations).EnsureAsync(OwnRow(), CancellationToken.None));

        var check = await Service(db, destinations).CheckOnDeployAsync(OwnRow(), "app-1", null, CancellationToken.None);
        Assert.Equal(PlatformNetworkPlacement.NotChecked, check.Placement);
        Assert.Empty(check.Lines);
    }

    private static Mock<IProviderNetworkDestinations> Ensuring(string destination, ApplicationDestinationRead read)
    {
        var destinations = new Mock<IProviderNetworkDestinations>();
        destinations.Setup(d => d.EnsureDestinationAsync(It.IsAny<ProviderCredentials>(), PlatformServer, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProviderCredentials _, string _, string network, CancellationToken _) => new ProviderDestination(destination, network, false));
        destinations.Setup(d => d.ReadApplicationDestinationAsync(It.Is<ProviderCredentials>(c => IsOperator(c)), "app-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(read);
        return destinations;
    }

    [Fact]
    public async Task CheckOnDeploy_AnAppOnTheUsersOwnNetwork_IsPrivate()
    {
        await using var db = Db();
        var row = await PlatformRowAsync(db);

        var check = await Service(db, Ensuring("dest-u1", new(LiveReadState.Found, "dest-u1", null)))
            .CheckOnDeployAsync(row, "app-1", null, CancellationToken.None);

        Assert.Equal(PlatformNetworkPlacement.Private, check.Placement);
        Assert.Equal("dest-u1", row.PlatformDestinationUuid);
    }

    /// <summary>
    /// An app made before 6.2 sits on the network every user shares. DeployAt does not move it (Coolify's
    /// move endpoint is unverified and the app's database would have to move with it), so every deploy
    /// says so instead of leaving it silently reachable.
    /// </summary>
    [Fact]
    public async Task CheckOnDeploy_AnAppMadeBeforeUsersHadNetworks_IsNamedInTheDeployLog()
    {
        await using var db = Db();
        var row = await PlatformRowAsync(db);

        var check = await Service(db, Ensuring("dest-u1", new(LiveReadState.Found, "dest-default", null, PlatformServer)))
            .CheckOnDeployAsync(row, "app-1", null, CancellationToken.None);

        Assert.Equal(PlatformNetworkPlacement.Shared, check.Placement);
        Assert.Contains(check.Lines, l => l.Contains("other users", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// "Shares one with other users" is a claim about the app's server. When Coolify named no server and
    /// DeployAt has none recorded, the user's network it compared against may be on another server
    /// altogether, so the honest answer is could-not-check (review of 6.2).
    /// </summary>
    [Fact]
    public async Task CheckOnDeploy_AnAppWhoseServerNobodyKnows_IsCouldNotCheck_NotShared()
    {
        await using var db = Db();
        var row = await PlatformRowAsync(db);

        var check = await Service(db, Ensuring("dest-u1", new(LiveReadState.Found, "dest-default", null)))
            .CheckOnDeployAsync(row, "app-1", null, CancellationToken.None);

        Assert.Equal(PlatformNetworkPlacement.CouldNotCheck, check.Placement);
        Assert.DoesNotContain(check.Lines, l => l.Contains("other users", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task CheckOnDeploy_AnAppWhoseNetworkCannotBeRead_SaysItCouldNotCheck()
    {
        await using var db = Db();
        var row = await PlatformRowAsync(db);

        var check = await Service(db, Ensuring("dest-u1", new(LiveReadState.CouldNotRead, null, "Coolify answered 502.")))
            .CheckOnDeployAsync(row, "app-1", null, CancellationToken.None);

        Assert.Equal(PlatformNetworkPlacement.CouldNotCheck, check.Placement);
        Assert.Contains(check.Lines, l => l.Contains("could not check", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task CheckOnDeploy_WhenTheNetworkCannotBeMade_SaysSo_AndNeverFailsTheDeploy()
    {
        await using var db = Db();
        var row = await PlatformRowAsync(db);
        var destinations = new Mock<IProviderNetworkDestinations>();
        destinations.Setup(d => d.EnsureDestinationAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DeployAIException(ProviderDestinationErrorCodes.Unavailable, "Coolify answered 500 for the server's networks."));

        var check = await Service(db, destinations).CheckOnDeployAsync(row, "app-1", null, CancellationToken.None);

        Assert.Equal(PlatformNetworkPlacement.CouldNotCheck, check.Placement);
        Assert.Contains(check.Lines, l => l.Contains("Coolify answered 500", StringComparison.Ordinal));
    }

    // ---- a user with a dedicated server (plan item 6.5) ----

    private const string DedicatedServer = "server-dedicated";

    private static Mock<IPlatformPlacement> PlacedOn(string server, bool dedicated)
    {
        var placement = new Mock<IPlatformPlacement>();
        placement.Setup(p => p.PlaceAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlatformPlacement(server, dedicated));
        return placement;
    }

    private static PlatformDestinationService Service(
        DeployAIDbContext db, Mock<IProviderNetworkDestinations> destinations, Mock<IPlatformPlacement> placement) =>
        new(db, destinations.Object, Microsoft.Extensions.Options.Options.Create(Configured), placement.Object);

    /// <summary>
    /// New apps go wherever placement puts them, and a destination belongs to one server: a network made
    /// on the shared server is no use to an app created on the user's dedicated one.
    /// </summary>
    [Fact]
    public async Task Ensure_MakesTheNetworkOnTheServerPlacementPicks_TheUsersDedicatedServerOnceReady()
    {
        await using var db = Db();
        var row = await PlatformRowAsync(db);
        var destinations = new Mock<IProviderNetworkDestinations>();
        destinations.Setup(d => d.EnsureDestinationAsync(It.IsAny<ProviderCredentials>(), DedicatedServer, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProviderDestination("dest-dedicated", PlatformDestinationService.NetworkNameFor(row.UserId), true));

        var uuid = await Service(db, destinations, PlacedOn(DedicatedServer, dedicated: true)).EnsureAsync(row, CancellationToken.None);

        Assert.Equal("dest-dedicated", uuid);
        destinations.Verify(d => d.EnsureDestinationAsync(It.IsAny<ProviderCredentials>(), PlatformServer, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// A user moved to a dedicated server keeps the apps they made on the shared one. Each is judged
    /// against the user's network on the server it actually runs on, not the dedicated server's.
    /// </summary>
    [Fact]
    public async Task CheckOnDeploy_AnOlderAppOnTheSharedServer_IsJudgedAgainstTheUsersNetworkThere()
    {
        await using var db = Db();
        var row = await PlatformRowAsync(db);
        var destinations = new Mock<IProviderNetworkDestinations>();
        destinations.Setup(d => d.EnsureDestinationAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProviderCredentials _, string server, string network, CancellationToken _) =>
                new ProviderDestination(server == PlatformServer ? "dest-shared-mine" : "dest-dedicated", network, false));
        destinations.Setup(d => d.ReadApplicationDestinationAsync(It.IsAny<ProviderCredentials>(), "app-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApplicationDestinationRead(LiveReadState.Found, "dest-shared-mine", null, PlatformServer));

        var check = await Service(db, destinations, PlacedOn(DedicatedServer, dedicated: true))
            .CheckOnDeployAsync(row, "app-1", null, CancellationToken.None);

        Assert.Equal(PlatformNetworkPlacement.Private, check.Placement);
        Assert.Equal("dest-dedicated", row.PlatformDestinationUuid);
    }

    /// <summary>
    /// When Coolify does not nest the app's server, the server DeployAt recorded for the target is the
    /// one its network is judged on. Judging it against the dedicated server's network named a private
    /// app on the shared server as shared (review of 6.2/6.5): a destination belongs to one server.
    /// </summary>
    [Fact]
    public async Task CheckOnDeploy_AnAppCoolifyNamedNoServerFor_IsJudgedOnTheTargetsRecordedServer()
    {
        await using var db = Db();
        var row = await PlatformRowAsync(db);
        var destinations = new Mock<IProviderNetworkDestinations>();
        destinations.Setup(d => d.EnsureDestinationAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProviderCredentials _, string server, string network, CancellationToken _) =>
                new ProviderDestination(server == PlatformServer ? "dest-shared-mine" : "dest-dedicated", network, false));
        destinations.Setup(d => d.ReadApplicationDestinationAsync(It.IsAny<ProviderCredentials>(), "app-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApplicationDestinationRead(LiveReadState.Found, "dest-shared-mine", null, ServerId: null));

        var check = await Service(db, destinations, PlacedOn(DedicatedServer, dedicated: true))
            .CheckOnDeployAsync(row, "app-1", PlatformServer, CancellationToken.None);

        Assert.Equal(PlatformNetworkPlacement.Private, check.Placement);
    }

    /// <summary>
    /// The could-not-check line used to say new apps and databases are not created until the network can
    /// be checked; with a network already stored they are, so the line no longer says otherwise.
    /// </summary>
    [Fact]
    public async Task CheckOnDeploy_ThatCannotReachCoolify_WithANetworkStored_DoesNotSayCreatesAreBlocked()
    {
        await using var db = Db();
        var row = await PlatformRowAsync(db, destination: "dest-u1");
        var destinations = new Mock<IProviderNetworkDestinations>();
        destinations.Setup(d => d.EnsureDestinationAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DeployAIException(ProviderDestinationErrorCodes.Unavailable, "Coolify answered 500 for the server's networks."));

        var check = await Service(db, destinations).CheckOnDeployAsync(row, "app-1", null, CancellationToken.None);

        Assert.Equal(PlatformNetworkPlacement.CouldNotCheck, check.Placement);
        Assert.DoesNotContain(check.Lines, l => l.Contains("not created", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Nobody else runs anything on a user's dedicated server, so even its default network is theirs alone.</summary>
    [Fact]
    public async Task CheckOnDeploy_AnAppOnTheUsersDedicatedServer_IsPrivate_WhateverNetworkItIsOn()
    {
        await using var db = Db();
        var row = await PlatformRowAsync(db);
        var destinations = Ensuring("dest-dedicated", new(LiveReadState.Found, "dest-default", null, DedicatedServer));
        destinations.Setup(d => d.EnsureDestinationAsync(It.IsAny<ProviderCredentials>(), DedicatedServer, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProviderDestination("dest-dedicated", "n", false));

        var check = await Service(db, destinations, PlacedOn(DedicatedServer, dedicated: true))
            .CheckOnDeployAsync(row, "app-1", null, CancellationToken.None);

        Assert.Equal(PlatformNetworkPlacement.Private, check.Placement);
    }

    // ---- the token every Coolify call reads ----

    private static ProviderCredentialTokenService Tokens(DeployAIDbContext db) =>
        new(new PassthroughEncryption(), Mock.Of<IRailwayOAuthService>(), db, Microsoft.Extensions.Options.Options.Create(Configured));

    [Fact]
    public async Task ThePlatformToken_CarriesTheUsersStoredDestination()
    {
        await using var db = Db();
        var row = await PlatformRowAsync(db, destination: "dest-u1");

        var token = await Tokens(db).GetTokenAsync(row, CancellationToken.None);

        Assert.Equal("dest-u1", CoolifyCredentialStorage.TryParse(token)!.DestinationUuid);
    }

    /// <summary>
    /// Every read of the token (logs, status, env vars) went through the network ensure when the user had
    /// none stored: a Coolify call per read, the whole HttpClient timeout when Coolify was down, and a
    /// SaveChanges on the caller's context (review of 6.2). The ensure belongs to creates and deploys; a
    /// read carries what is stored, with or without a network, and asks Coolify nothing.
    /// </summary>
    [Theory]
    [InlineData("dest-u1")]
    [InlineData(null)]
    public async Task ThePlatformToken_AsksCoolifyNothing_WithOrWithoutAStoredNetwork(string? stored)
    {
        await using var db = Db();
        var row = await PlatformRowAsync(db, destination: stored);
        // The token service no longer holds anything that can reach Coolify; this pins what a read returns.
        var token = await Tokens(db).GetTokenAsync(row, CancellationToken.None);

        Assert.Equal(stored, CoolifyCredentialStorage.TryParse(token)!.DestinationUuid);
        db.ChangeTracker.Clear();
        Assert.Equal(stored, (await db.ProviderCredentials.SingleAsync(c => c.Id == row.Id)).PlatformDestinationUuid);
    }

    /// <summary>
    /// The network id is stored on its own: the caller's context may hold changes of its own that are not
    /// ready to save, and the ensure used to save them with it (review of 6.2).
    /// </summary>
    [Fact]
    public async Task Ensure_StoresTheNetwork_WithoutSavingTheCallersOtherPendingChanges()
    {
        await using var db = Db();
        var row = await PlatformRowAsync(db);
        var destinations = new Mock<IProviderNetworkDestinations>();
        destinations.Setup(d => d.EnsureDestinationAsync(It.IsAny<ProviderCredentials>(), PlatformServer, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProviderDestination("dest-u1", "n", Created: true));
        row.Label = "half-edited by the caller";

        await Service(db, destinations).EnsureAsync(row, CancellationToken.None);

        await using var fresh = new DeployAIDbContext((DbContextOptions<DeployAIDbContext>)db.GetService<IDbContextOptions>());
        var stored = await fresh.ProviderCredentials.AsNoTracking().SingleAsync(c => c.Id == row.Id);
        Assert.Equal("dest-u1", stored.PlatformDestinationUuid);
        Assert.Equal(PlatformConnectionService.StoredLabel, stored.Label);
    }
}
