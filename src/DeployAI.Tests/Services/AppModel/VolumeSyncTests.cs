using DeployAI.Api.Services.AppModel;
using DeployAI.Core.AppSpec;
using DeployAI.Core.Providers;
using DeployAI.Data;
using DeployAI.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;
using RemovalProposalRow = DeployAI.Data.Entities.RemovalProposal;

namespace DeployAI.Tests.Services.AppModel;

/// <summary>
/// <see cref="VolumeSync"/> (plan item 3.44): a confirmed volume is ensured on every deploy, so one
/// confirmed after the app was created still reaches it; a volume nobody wants any more is only ever
/// deleted with the user's consent; a storage no row owns is never proposed or touched; and a read
/// that failed changes nothing, approvals included.
/// </summary>
public class VolumeSyncTests
{
    internal static readonly ProviderCredentials Credentials = new("coolify-token");
    internal const string AppUuid = "app-uuid-1";

    [Fact]
    public async Task AConfirmedVolume_IsCreated_AndTheProvidersIdIsStoredOnTheRow()
    {
        await using var f = await Fixture.CreateAsync();
        var row = f.AddVolume("data", "/data", confirmed: true);

        var lines = await f.SyncAsync();

        var ensured = Assert.Single(f.Ensured);
        Assert.Equal(new VolumeSpec(VolumeNames.For(AppUuid, "data"), "/data"), ensured);
        var stored = await f.ReloadAsync(row.Id);
        Assert.Equal("st-1", stored!.ProviderStorageId);
        Assert.Equal(f.Target.Id, stored.DeployTargetId);
        Assert.Contains($"Created volume {VolumeNames.For(AppUuid, "data")} at /data on api.", lines);
        Assert.Contains(VolumeWarnings.ZeroDowntime, lines);
    }

    [Fact]
    public async Task TheSecondDeploy_FindsTheVolumePresent_AndCreatesNothing()
    {
        await using var f = await Fixture.CreateAsync();
        var row = f.AddVolume("data", "/data", confirmed: true);
        await f.SyncAsync();
        var updatedAt = (await f.ReloadAsync(row.Id))!.UpdatedAt;

        var lines = await f.SyncAsync();

        Assert.Equal(1, f.Creates);
        Assert.DoesNotContain(lines, l => l.StartsWith("Created volume", StringComparison.Ordinal));
        var stored = await f.ReloadAsync(row.Id);
        Assert.Equal("st-1", stored!.ProviderStorageId);
        Assert.Equal(updatedAt, stored.UpdatedAt);
        Assert.Contains(VolumeWarnings.ZeroDowntime, lines);
    }

    [Fact]
    public async Task AnUnconfirmedDeclaredVolume_IsCreated_Stamped_AndCarriesTheWarning()
    {
        // D-A: a declared row an older build left waiting for a confirmation is created all the same.
        await using var f = await Fixture.CreateAsync();
        var row = f.AddVolume("data", "/data", confirmed: false, declaredIn: "docker-compose.yml");

        var lines = await f.SyncAsync();

        var ensured = Assert.Single(f.Ensured);
        Assert.Equal(new VolumeSpec(VolumeNames.For(AppUuid, "data"), "/data"), ensured);
        var stored = await f.ReloadAsync(row.Id);
        Assert.Equal("st-1", stored!.ProviderStorageId);
        Assert.NotNull(stored.ConfirmedAt);
        Assert.Contains(VolumeWarnings.ZeroDowntime, lines);
        Assert.DoesNotContain(lines, l => l.Contains("confirm it", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnUnreadableApp_IsOneCouldNotLine_NothingIsCreated_AndNoApprovalIsWithdrawn()
    {
        await using var f = await Fixture.CreateAsync();
        f.AddVolume("data", "/data", confirmed: true);
        var removed = f.AddVolume("old", "/old", confirmed: true, storageId: "st-old", removed: true);
        f.Live.Add(new LiveVolume("st-old", VolumeNames.For(AppUuid, "old"), "/old", true));
        await f.SyncAsync();
        var proposal = Assert.Single(await f.ProposalsAsync());
        await f.Consent.ApproveAsync(f.Project.Id, proposal.Id, Guid.NewGuid(), CancellationToken.None);
        f.Ensured.Clear();
        f.ConsentSyncs = 0;
        f.ReadFails = "Coolify answered 500 when asked for the app's storages.";

        var lines = await f.SyncAsync();

        Assert.Equal(
            ["Could not check volumes on api (Coolify answered 500 when asked for the app's storages.); none were created or removed."],
            lines);
        Assert.Empty(f.Ensured);
        Assert.Equal(0, f.ConsentSyncs);
        Assert.Equal(0, f.Deletes);
        Assert.Equal(RemovalStatusValues.Approved, Assert.Single(await f.ProposalsAsync()).Status);
        Assert.NotNull(await f.ReloadAsync(removed.Id));
    }

    [Fact]
    public async Task ARemovedVolumeStillOnTheApp_IsProposedForRemoval_NotDeleted()
    {
        await using var f = await Fixture.CreateAsync();
        var row = f.AddVolume("data", "/data", confirmed: true, storageId: "st-9", removed: true);
        f.Live.Add(new LiveVolume("st-9", VolumeNames.For(AppUuid, "data"), "/data", true));

        var lines = await f.SyncAsync();

        var proposal = Assert.Single(await f.ProposalsAsync());
        Assert.Equal(RemovalKindValues.Volume, proposal.Kind);
        Assert.Equal(f.Target.Id, proposal.DeployTargetId);
        Assert.Equal(f.Service.Id, proposal.ServiceId);
        Assert.Equal("st-9", proposal.Subject);
        Assert.Equal("The volume at /data on api is no longer wanted; removing it deletes the files in it.", proposal.Reason);
        Assert.Equal(RemovalStatusValues.Proposed, proposal.Status);
        Assert.Equal(0, f.Deletes);
        Assert.NotNull(await f.ReloadAsync(row.Id));
        Assert.Empty(f.Ensured);
        Assert.Contains(VolumeWarnings.ZeroDowntime, lines);
    }

    [Fact]
    public async Task AnApprovedRemoval_DeletesThatStorageOnce_RecordsIt_AndDropsTheRow()
    {
        await using var f = await Fixture.CreateAsync();
        var row = f.AddVolume("data", "/data", confirmed: true, storageId: "st-9", removed: true);
        f.Live.Add(new LiveVolume("st-9", VolumeNames.For(AppUuid, "data"), "/data", true));
        f.Live.Add(new LiveVolume("st-other", "someone-elses", "/other", true));
        await f.SyncAsync();
        var proposal = Assert.Single(await f.ProposalsAsync());
        await f.Consent.ApproveAsync(f.Project.Id, proposal.Id, Guid.NewGuid(), CancellationToken.None);

        var lines = await f.SyncAsync();

        Assert.Equal(["st-9"], f.DeletedIds);
        Assert.Equal(RemovalStatusValues.Applied, Assert.Single(await f.ProposalsAsync()).Status);
        Assert.Null(await f.ReloadAsync(row.Id));
        Assert.Contains("Removed the volume at /data on api and the files in it.", lines);
        Assert.DoesNotContain(VolumeWarnings.ZeroDowntime, lines);
    }

    [Fact]
    public async Task ARemovalTheProviderRefuses_IsRecordedFailed_AndTheRowAndItsFilesAreKept()
    {
        await using var f = await Fixture.CreateAsync();
        var row = f.AddVolume("data", "/data", confirmed: true, storageId: "st-9", removed: true);
        f.Live.Add(new LiveVolume("st-9", VolumeNames.For(AppUuid, "data"), "/data", true));
        await f.SyncAsync();
        var proposal = Assert.Single(await f.ProposalsAsync());
        await f.Consent.ApproveAsync(f.Project.Id, proposal.Id, Guid.NewGuid(), CancellationToken.None);
        f.DeleteThrows = new HttpRequestException("token=secret");

        var lines = await f.SyncAsync();

        Assert.Equal(RemovalStatusValues.Failed, Assert.Single(await f.ProposalsAsync()).Status);
        Assert.NotNull(await f.ReloadAsync(row.Id));
        Assert.Contains("Could not remove the volume at /data on api: the provider could not be reached.", lines);
        Assert.DoesNotContain(lines, l => l.Contains("secret", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AStorageNoRowOwns_IsNeverProposed_OrTouched()
    {
        await using var f = await Fixture.CreateAsync();
        f.AddVolume("data", "/data", confirmed: true);
        f.Live.Add(new LiveVolume("st-unowned", "manual-volume", "/var/lib/manual", true));

        await f.SyncAsync();
        await f.SyncAsync();

        Assert.Empty(await f.ProposalsAsync());
        Assert.Equal(0, f.Deletes);
        Assert.Contains(f.Live, v => v.StorageId == "st-unowned");
    }

    [Fact]
    public async Task ARemovedRowWhoseStorageIsAlreadyGone_IsDeletedSilently()
    {
        await using var f = await Fixture.CreateAsync();
        var row = f.AddVolume("data", "/data", confirmed: true, storageId: "st-gone", removed: true);

        var lines = await f.SyncAsync();

        Assert.Null(await f.ReloadAsync(row.Id));
        Assert.Empty(await f.ProposalsAsync());
        Assert.Equal(0, f.Deletes);
        Assert.Empty(lines);
    }

    [Fact]
    public async Task ARemovedRowNeverCreated_IsDeletedWithNoProviderCall()
    {
        await using var f = await Fixture.CreateAsync();
        var row = f.AddVolume("data", "/data", confirmed: true, removed: true);

        var lines = await f.SyncAsync();

        Assert.Null(await f.ReloadAsync(row.Id));
        Assert.Equal(0, f.Reads);
        Assert.Empty(lines);
    }

    [Fact]
    public async Task AMountPathTakenBySomethingElse_IsNamed_AndNothingIsStored()
    {
        await using var f = await Fixture.CreateAsync();
        var row = f.AddVolume("data", "/data", confirmed: true);
        f.Live.Add(new LiveVolume("st-file", "config", "/data", false));

        var lines = await f.SyncAsync();

        Assert.Null((await f.ReloadAsync(row.Id))!.ProviderStorageId);
        Assert.Contains(lines, l => l.StartsWith("Could not add the volume at /data on api: ", StringComparison.Ordinal));
        Assert.DoesNotContain(VolumeWarnings.ZeroDowntime, lines);
    }

    [Fact]
    public async Task AProviderThatThrows_NeverFailsTheDeploy()
    {
        await using var f = await Fixture.CreateAsync();
        f.AddVolume("data", "/data", confirmed: true);
        f.ReadThrows = new HttpRequestException("token=secret leaked");

        var lines = await f.SyncAsync();

        var line = Assert.Single(lines);
        Assert.StartsWith("Could not check volumes on api", line, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", line, StringComparison.Ordinal);
    }

    /// <summary>The real consent store, counting its syncs.</summary>
    internal sealed class CountingConsent(RemovalConsentService inner, Fixture owner) : IRemovalConsentService
    {
        public Task<IReadOnlyDictionary<string, RemovalProposalRow>> SyncAsync(Guid projectId, RemovalKind kind, Guid? deployTargetId,
            IReadOnlyList<RemovalCandidate> candidates, CancellationToken ct)
        {
            owner.ConsentSyncs++;
            return inner.SyncAsync(projectId, kind, deployTargetId, candidates, ct);
        }

        public Task<IReadOnlyList<RemovalProposalRow>> ListAsync(Guid projectId, CancellationToken ct) => inner.ListAsync(projectId, ct);
        public Task<RemovalDecisionResult> ApproveAsync(Guid projectId, Guid id, Guid userId, CancellationToken ct) => inner.ApproveAsync(projectId, id, userId, ct);
        public Task<RemovalDecisionResult> DismissAsync(Guid projectId, Guid id, Guid userId, CancellationToken ct) => inner.DismissAsync(projectId, id, userId, ct);
        public Task<IReadOnlyList<RemovalProposalRow>> ApprovedAsync(Guid projectId, RemovalKind kind, Guid? deployTargetId, CancellationToken ct) =>
            inner.ApprovedAsync(projectId, kind, deployTargetId, ct);
        public Task RecordOutcomeAsync(Guid id, bool applied, string? outcome, CancellationToken ct) => inner.RecordOutcomeAsync(id, applied, outcome, ct);
    }

    internal sealed class Fixture : IAsyncDisposable
    {
        private Fixture(DeployAIDbContext db)
        {
            Db = db;
            Consent = new CountingConsent(new RemovalConsentService(db, TimeProvider.System), this);
        }

        public DeployAIDbContext Db { get; }
        public IRemovalConsentService Consent { get; }
        public Project Project { get; private set; } = null!;
        public Service Service { get; private set; } = null!;
        public DeployTarget Target { get; private set; } = null!;
        public List<LiveVolume> Live { get; } = [];
        public List<VolumeSpec> Ensured { get; } = [];
        public List<string> DeletedIds { get; } = [];
        public int Creates { get; private set; }
        public int Reads { get; private set; }
        public int Deletes => DeletedIds.Count;
        public int ConsentSyncs { get; set; }
        public string? ReadFails { get; set; }

        /// <summary>A real provider to sync through instead of the recording fake (the boundary tests).</summary>
        public IDeploymentProvider? Provider { get; set; }

        public ProviderCredentials Creds { get; set; } = Credentials;
        public Exception? ReadThrows { get; set; }
        public Exception? DeleteThrows { get; set; }

        public static async Task<Fixture> CreateAsync()
        {
            var db = new DeployAIDbContext(new DbContextOptionsBuilder<DeployAIDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                .Options);
            var f = new Fixture(db);
            var now = DateTimeOffset.UtcNow;
            f.Project = new Project
            {
                Id = Guid.NewGuid(), UserId = Guid.NewGuid(), Name = "Shop", GitHubRepoFullName = "acme/shop",
                DefaultBranch = "main", CreatedAt = now, UpdatedAt = now
            };
            f.Service = new Service
            {
                Id = Guid.NewGuid(), ProjectId = f.Project.Id, Name = "api", Kind = ServiceKindValues.Web,
                Origin = Service.Origins.Target, UnitPath = "api", ConfirmedAt = now, CreatedAt = now, UpdatedAt = now
            };
            f.Target = new DeployTarget
            {
                Id = Guid.NewGuid(), ProjectId = f.Project.Id, ProviderName = "coolify", CredentialId = Guid.NewGuid(),
                ProviderProjectId = AppUuid, ConfigJson = """{"role":"server"}""", ServiceId = f.Service.Id, CreatedAt = now
            };
            db.Projects.Add(f.Project);
            db.Services.Add(f.Service);
            db.DeployTargets.Add(f.Target);
            await db.SaveChangesAsync();
            return f;
        }

        public Volume AddVolume(string name, string mountPath, bool confirmed, string? storageId = null, bool removed = false,
            string? declaredIn = null)
        {
            var now = DateTimeOffset.UtcNow.AddMinutes(-5);
            var row = new Volume
            {
                Id = Guid.NewGuid(), ProjectId = Project.Id, ServiceId = Service.Id, Name = name, MountPath = mountPath,
                Origin = declaredIn is null ? VolumeOriginValues.User : VolumeOriginValues.Declared, DeclaredIn = declaredIn,
                ConfirmedAt = confirmed ? now : null, RemovedAt = removed ? now : null,
                ProviderStorageId = storageId, DeployTargetId = storageId is null ? null : Target.Id,
                CreatedAt = now, UpdatedAt = now
            };
            Db.Volumes.Add(row);
            Db.SaveChanges();
            return row;
        }

        public async Task<Volume?> ReloadAsync(Guid id)
        {
            Db.ChangeTracker.Clear();
            return await Db.Volumes.AsNoTracking().FirstOrDefaultAsync(v => v.Id == id);
        }

        public async Task<List<RemovalProposalRow>> ProposalsAsync()
        {
            Db.ChangeTracker.Clear();
            return await Db.RemovalProposals.AsNoTracking().ToListAsync();
        }

        public Task<IReadOnlyList<string>> SyncAsync()
        {
            Db.ChangeTracker.Clear();
            return Sync().SyncAsync(Project, Target, Creds, CancellationToken.None);
        }

        private VolumeSync Sync()
        {
            var provider = new Mock<IDeploymentProvider>();
            var volumes = provider.As<IProviderVolumes>();
            volumes.Setup(p => p.ReadAsync(Credentials, AppUuid, It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    Reads++;
                    if (ReadThrows is not null)
                        return Task.FromException<VolumesRead>(ReadThrows);
                    return Task.FromResult(ReadFails is null
                        ? new VolumesRead(LiveReadState.Found, null, Live.ToList())
                        : new VolumesRead(LiveReadState.CouldNotRead, ReadFails, []));
                });
            volumes.Setup(p => p.EnsureAsync(Credentials, AppUuid, It.IsAny<VolumeSpec>(), It.IsAny<CancellationToken>()))
                .Returns((ProviderCredentials _, string _, VolumeSpec spec, CancellationToken _) =>
                {
                    Ensured.Add(spec);
                    var atPath = Live.FirstOrDefault(v => v.MountPath == spec.MountPath);
                    if (atPath is not null)
                    {
                        return Task.FromResult(atPath.IsPersistent && atPath.Name == spec.Name
                            ? new VolumeEnsureResult(VolumeEnsureOutcome.AlreadyPresent, atPath.StorageId, null)
                            : new VolumeEnsureResult(VolumeEnsureOutcome.MountPathTaken, atPath.StorageId,
                                $"{spec.MountPath} is already mounted on this app by something else; DeployAt left it as it is."));
                    }

                    Creates++;
                    var id = $"st-{Creates}";
                    Live.Add(new LiveVolume(id, spec.Name, spec.MountPath, true));
                    return Task.FromResult(new VolumeEnsureResult(VolumeEnsureOutcome.Created, id, null));
                });
            volumes.Setup(p => p.DeleteAsync(Credentials, AppUuid, It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns((ProviderCredentials _, string _, string storageId, CancellationToken _) =>
                {
                    if (DeleteThrows is not null)
                        return Task.FromException<bool>(DeleteThrows);
                    DeletedIds.Add(storageId);
                    Live.RemoveAll(v => v.StorageId == storageId);
                    return Task.FromResult(true);
                });

            var factory = new Mock<IProviderFactory>();
            factory.Setup(p => p.GetProvider("coolify")).Returns(Provider ?? provider.Object);
            return new VolumeSync(Db, factory.Object, Consent, NullLogger<VolumeSync>.Instance);
        }

        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }
}
