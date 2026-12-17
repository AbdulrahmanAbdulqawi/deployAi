using DeployAI.Api.Services.AppModel;
using DeployAI.Core.AppSpec;
using DeployAI.Data;
using DeployAI.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace DeployAI.Tests.Services.AppModel;

/// <summary>
/// <see cref="RemovalConsentService"/> (plan item 3.21): DD-7 lets DeployAt delete only with the user's
/// consent shown in the plan. The store must never let an approval outlive the plan that showed it —
/// a candidate the latest plan drops is withdrawn — and must never ask again about a removal the user
/// already said no to.
/// </summary>
public class RemovalConsentServiceTests
{
    [Fact]
    public async Task Sync_NewCandidate_IsProposed()
    {
        await using var f = await Fixture.CreateAsync();

        var rows = await f.Service.SyncAsync(f.ProjectId, RemovalKind.EnvKey, f.TargetA,
            [EnvKey(f.TargetA, "OLD_KEY")], CancellationToken.None);

        var row = rows["OLD_KEY"];
        Assert.Equal(RemovalStatusValues.Proposed, row.Status);
        Assert.Equal(RemovalKindValues.EnvKey, row.Kind);
        Assert.Equal(f.TargetA, row.DeployTargetId);
        Assert.Equal(f.Clock.GetUtcNow(), row.ProposedAt);
        Assert.Equal(f.Clock.GetUtcNow(), row.LastProposedAt);
        Assert.Null(row.DecidedAt);
        Assert.Single(await f.Db.RemovalProposals.ToListAsync());
    }

    [Fact]
    public void RemovalKindValues_Volume_RoundTripsAsItsStoredValue()
    {
        // Persisted: a renamed value would orphan every stored volume proposal (plan item 3.42).
        Assert.Equal("volume", RemovalKindValues.ToValue(RemovalKind.Volume));
        Assert.True(RemovalKindValues.TryParse("volume", out var parsed));
        Assert.Equal(RemovalKind.Volume, parsed);
        Assert.True(RemovalKindValues.TryParse("VOLUME", out parsed));
        Assert.Equal(RemovalKind.Volume, parsed);
    }

    [Fact]
    public async Task Sync_AVolumeCandidate_IsStoredAsAVolumeProposal_KeyedByProviderStorageId()
    {
        await using var f = await Fixture.CreateAsync();

        var rows = await f.Service.SyncAsync(f.ProjectId, RemovalKind.Volume, f.TargetA,
            [new RemovalCandidate(RemovalKind.Volume, f.TargetA, null, "storage-uuid-1", "You removed this volume.")],
            CancellationToken.None);

        var row = rows["storage-uuid-1"];
        Assert.Equal("volume", row.Kind);
        Assert.Equal(RemovalStatusValues.Proposed, row.Status);
    }

    [Fact]
    public async Task Sync_ReProposingAnApprovedCandidate_KeepsItApproved_AndRefreshesReason()
    {
        await using var f = await Fixture.CreateAsync();
        var first = (await f.Service.SyncAsync(f.ProjectId, RemovalKind.EnvKey, f.TargetA,
            [EnvKey(f.TargetA, "OLD_KEY")], CancellationToken.None))["OLD_KEY"];
        Assert.Equal(RemovalDecisionOutcome.Decided, (await f.Service.ApproveAsync(f.ProjectId, first.Id, f.UserId, CancellationToken.None)).Outcome);

        f.Clock.Advance(TimeSpan.FromHours(1));
        var again = (await f.Service.SyncAsync(f.ProjectId, RemovalKind.EnvKey, f.TargetA,
            [EnvKey(f.TargetA, "OLD_KEY", "Still not read by any code.")], CancellationToken.None))["OLD_KEY"];

        Assert.Equal(first.Id, again.Id);
        Assert.Equal(RemovalStatusValues.Approved, again.Status);
        Assert.Equal("Still not read by any code.", again.Reason);
        Assert.Equal(f.Clock.GetUtcNow(), again.LastProposedAt);
        Assert.Single(await f.Db.RemovalProposals.ToListAsync());
    }

    [Fact]
    public async Task Sync_CandidateMissingFromTheLatestPlan_WithdrawsAnApproval()
    {
        await using var f = await Fixture.CreateAsync();
        var rows = await f.Service.SyncAsync(f.ProjectId, RemovalKind.EnvKey, f.TargetA,
            [EnvKey(f.TargetA, "OLD_KEY"), EnvKey(f.TargetA, "OTHER")], CancellationToken.None);
        await f.Service.ApproveAsync(f.ProjectId, rows["OLD_KEY"].Id, f.UserId, CancellationToken.None);

        await f.Service.SyncAsync(f.ProjectId, RemovalKind.EnvKey, f.TargetA, [EnvKey(f.TargetA, "OTHER")], CancellationToken.None);

        Assert.Equal(RemovalStatusValues.Withdrawn, (await f.Db.RemovalProposals.SingleAsync(r => r.Subject == "OLD_KEY")).Status);
        Assert.Equal(RemovalStatusValues.Proposed, (await f.Db.RemovalProposals.SingleAsync(r => r.Subject == "OTHER")).Status);
        Assert.Empty(await f.Service.ApprovedAsync(f.ProjectId, RemovalKind.EnvKey, f.TargetA, CancellationToken.None));
    }

    [Fact]
    public async Task Sync_DismissedCandidate_IsNotReopened()
    {
        await using var f = await Fixture.CreateAsync();
        var row = (await f.Service.SyncAsync(f.ProjectId, RemovalKind.EnvKey, f.TargetA,
            [EnvKey(f.TargetA, "OLD_KEY")], CancellationToken.None))["OLD_KEY"];
        await f.Service.DismissAsync(f.ProjectId, row.Id, f.UserId, CancellationToken.None);

        var again = (await f.Service.SyncAsync(f.ProjectId, RemovalKind.EnvKey, f.TargetA,
            [EnvKey(f.TargetA, "OLD_KEY")], CancellationToken.None))["OLD_KEY"];

        Assert.Equal(RemovalStatusValues.Dismissed, again.Status);
        Assert.Single(await f.Db.RemovalProposals.ToListAsync());
    }

    [Theory]
    [InlineData(RemovalStatusValues.Applied)]
    [InlineData(RemovalStatusValues.Failed)]
    [InlineData(RemovalStatusValues.Withdrawn)]
    public async Task Sync_ClosedCandidateShownAgain_IsProposedAgain_AndNeedsNewConsent(string closed)
    {
        await using var f = await Fixture.CreateAsync();
        var row = (await f.Service.SyncAsync(f.ProjectId, RemovalKind.EnvKey, f.TargetA,
            [EnvKey(f.TargetA, "OLD_KEY")], CancellationToken.None))["OLD_KEY"];
        row.Status = closed;
        row.DecidedAt = f.Clock.GetUtcNow();
        row.DecidedByUserId = f.UserId;
        await f.Db.SaveChangesAsync();

        f.Clock.Advance(TimeSpan.FromDays(1));
        var again = (await f.Service.SyncAsync(f.ProjectId, RemovalKind.EnvKey, f.TargetA,
            [EnvKey(f.TargetA, "OLD_KEY")], CancellationToken.None))["OLD_KEY"];

        Assert.Equal(row.Id, again.Id);
        Assert.Equal(RemovalStatusValues.Proposed, again.Status);
        Assert.Equal(f.Clock.GetUtcNow(), again.LastProposedAt);
        Assert.Null(again.DecidedAt);
        Assert.Null(again.DecidedByUserId);
    }

    [Fact]
    public async Task Approve_FromProposed_RecordsUserAndTime()
    {
        await using var f = await Fixture.CreateAsync();
        var row = (await f.Service.SyncAsync(f.ProjectId, RemovalKind.Application, f.TargetA,
            [new RemovalCandidate(RemovalKind.Application, f.TargetA, null, "app-uuid-9", "No service runs here any more.")],
            CancellationToken.None))["app-uuid-9"];
        f.Clock.Advance(TimeSpan.FromMinutes(5));

        var result = await f.Service.ApproveAsync(f.ProjectId, row.Id, f.UserId, CancellationToken.None);

        Assert.Equal(RemovalDecisionOutcome.Decided, result.Outcome);
        Assert.Equal(RemovalStatusValues.Approved, result.Proposal!.Status);
        Assert.Equal(f.UserId, result.Proposal.DecidedByUserId);
        Assert.Equal(f.Clock.GetUtcNow(), result.Proposal.DecidedAt);
        Assert.Equal(["app-uuid-9"], (await f.Service.ApprovedAsync(f.ProjectId, RemovalKind.Application, f.TargetA, CancellationToken.None)).Select(r => r.Subject));
    }

    [Fact]
    public async Task Approve_FromDismissed_IsAllowed()
    {
        await using var f = await Fixture.CreateAsync();
        var row = (await f.Service.SyncAsync(f.ProjectId, RemovalKind.EnvKey, f.TargetA,
            [EnvKey(f.TargetA, "OLD_KEY")], CancellationToken.None))["OLD_KEY"];
        await f.Service.DismissAsync(f.ProjectId, row.Id, f.UserId, CancellationToken.None);

        var result = await f.Service.ApproveAsync(f.ProjectId, row.Id, f.UserId, CancellationToken.None);

        Assert.Equal(RemovalDecisionOutcome.Decided, result.Outcome);
        Assert.Equal(RemovalStatusValues.Approved, result.Proposal!.Status);
    }

    [Fact]
    public async Task Approve_FromWithdrawn_IsAConflict_AndChangesNothing()
    {
        await using var f = await Fixture.CreateAsync();
        var row = (await f.Service.SyncAsync(f.ProjectId, RemovalKind.EnvKey, f.TargetA,
            [EnvKey(f.TargetA, "OLD_KEY")], CancellationToken.None))["OLD_KEY"];
        await f.Service.SyncAsync(f.ProjectId, RemovalKind.EnvKey, f.TargetA, [], CancellationToken.None);

        var result = await f.Service.ApproveAsync(f.ProjectId, row.Id, f.UserId, CancellationToken.None);

        Assert.Equal(RemovalDecisionOutcome.Conflict, result.Outcome);
        var stored = await f.Db.RemovalProposals.SingleAsync();
        Assert.Equal(RemovalStatusValues.Withdrawn, stored.Status);
        Assert.Null(stored.DecidedByUserId);
    }

    [Fact]
    public async Task Dismiss_FromApproved_IsAConflict()
    {
        await using var f = await Fixture.CreateAsync();
        var row = (await f.Service.SyncAsync(f.ProjectId, RemovalKind.EnvKey, f.TargetA,
            [EnvKey(f.TargetA, "OLD_KEY")], CancellationToken.None))["OLD_KEY"];
        await f.Service.ApproveAsync(f.ProjectId, row.Id, f.UserId, CancellationToken.None);

        Assert.Equal(RemovalDecisionOutcome.Conflict, (await f.Service.DismissAsync(f.ProjectId, row.Id, f.UserId, CancellationToken.None)).Outcome);
    }

    [Fact]
    public async Task Approve_AnotherProjectsProposal_IsNotFound()
    {
        await using var f = await Fixture.CreateAsync();
        var row = (await f.Service.SyncAsync(f.ProjectId, RemovalKind.EnvKey, f.TargetA,
            [EnvKey(f.TargetA, "OLD_KEY")], CancellationToken.None))["OLD_KEY"];

        var result = await f.Service.ApproveAsync(Guid.NewGuid(), row.Id, f.UserId, CancellationToken.None);

        Assert.Equal(RemovalDecisionOutcome.NotFound, result.Outcome);
        Assert.Equal(RemovalStatusValues.Proposed, (await f.Db.RemovalProposals.SingleAsync()).Status);
    }

    [Fact]
    public async Task Sync_ScopesDoNotWithdrawEachOther()
    {
        await using var f = await Fixture.CreateAsync();
        var a = (await f.Service.SyncAsync(f.ProjectId, RemovalKind.EnvKey, f.TargetA,
            [EnvKey(f.TargetA, "OLD_KEY")], CancellationToken.None))["OLD_KEY"];
        await f.Service.ApproveAsync(f.ProjectId, a.Id, f.UserId, CancellationToken.None);
        await f.Service.SyncAsync(f.ProjectId, RemovalKind.Application, f.TargetA,
            [new RemovalCandidate(RemovalKind.Application, f.TargetA, null, "app-uuid-9", "Unused.")], CancellationToken.None);
        await f.Service.SyncAsync(f.ProjectId, RemovalKind.EnvKey, null,
            [EnvKey(null, "PROJECT_WIDE")], CancellationToken.None);

        // An empty plan for target B, another kind on A, and the project-wide scope must all leave A's
        // env-key approval alone.
        await f.Service.SyncAsync(f.ProjectId, RemovalKind.EnvKey, f.TargetB, [], CancellationToken.None);
        await f.Service.SyncAsync(f.ProjectId, RemovalKind.Application, f.TargetA, [], CancellationToken.None);
        await f.Service.SyncAsync(f.ProjectId, RemovalKind.EnvKey, null, [], CancellationToken.None);

        Assert.Equal(RemovalStatusValues.Approved, (await f.Db.RemovalProposals.SingleAsync(r => r.Subject == "OLD_KEY")).Status);
        Assert.Equal(RemovalStatusValues.Withdrawn, (await f.Db.RemovalProposals.SingleAsync(r => r.Subject == "app-uuid-9")).Status);
        Assert.Equal(RemovalStatusValues.Withdrawn, (await f.Db.RemovalProposals.SingleAsync(r => r.Subject == "PROJECT_WIDE")).Status);
    }

    [Fact]
    public async Task Sync_SameSubjectInTwoTargets_IsTwoRows()
    {
        await using var f = await Fixture.CreateAsync();
        await f.Service.SyncAsync(f.ProjectId, RemovalKind.EnvKey, f.TargetA, [EnvKey(f.TargetA, "OLD_KEY")], CancellationToken.None);
        await f.Service.SyncAsync(f.ProjectId, RemovalKind.EnvKey, f.TargetB, [EnvKey(f.TargetB, "OLD_KEY")], CancellationToken.None);
        await f.Service.SyncAsync(f.ProjectId, RemovalKind.EnvKey, null, [EnvKey(null, "OLD_KEY")], CancellationToken.None);
        await f.Service.SyncAsync(f.ProjectId, RemovalKind.EnvKey, null, [EnvKey(null, "OLD_KEY")], CancellationToken.None);

        Assert.Equal(3, await f.Db.RemovalProposals.CountAsync());
    }

    [Fact]
    public async Task List_IsOpenRowsAndThoseDecidedInTheLast30Days_NewestFirst()
    {
        await using var f = await Fixture.CreateAsync();
        var old = (await f.Service.SyncAsync(f.ProjectId, RemovalKind.EnvKey, f.TargetA, [EnvKey(f.TargetA, "OLD")], CancellationToken.None))["OLD"];
        await f.Service.DismissAsync(f.ProjectId, old.Id, f.UserId, CancellationToken.None);

        f.Clock.Advance(TimeSpan.FromDays(31));
        var rows = await f.Service.SyncAsync(f.ProjectId, RemovalKind.EnvKey, f.TargetB,
            [EnvKey(f.TargetB, "RECENT"), EnvKey(f.TargetB, "OPEN")], CancellationToken.None);
        await f.Service.DismissAsync(f.ProjectId, rows["RECENT"].Id, f.UserId, CancellationToken.None);
        f.Clock.Advance(TimeSpan.FromMinutes(1));
        await f.Service.SyncAsync(f.ProjectId, RemovalKind.EnvKey, null, [EnvKey(null, "NEWEST")], CancellationToken.None);
        // Another project's proposal never shows.
        await f.Service.SyncAsync(Guid.NewGuid(), RemovalKind.EnvKey, null, [EnvKey(null, "ELSEWHERE")], CancellationToken.None);

        var listed = await f.Service.ListAsync(f.ProjectId, CancellationToken.None);

        Assert.Equal("NEWEST", listed[0].Subject);
        Assert.Equal(["NEWEST", "OPEN", "RECENT"], listed.Select(r => r.Subject).OrderBy(s => s, StringComparer.Ordinal));
    }

    [Fact]
    public async Task RecordOutcome_MarksAppliedOrFailed()
    {
        await using var f = await Fixture.CreateAsync();
        var rows = await f.Service.SyncAsync(f.ProjectId, RemovalKind.EnvKey, f.TargetA,
            [EnvKey(f.TargetA, "A"), EnvKey(f.TargetA, "B")], CancellationToken.None);
        await f.Service.ApproveAsync(f.ProjectId, rows["A"].Id, f.UserId, CancellationToken.None);
        await f.Service.ApproveAsync(f.ProjectId, rows["B"].Id, f.UserId, CancellationToken.None);

        await f.Service.RecordOutcomeAsync(rows["A"].Id, applied: true, "Removed A.", CancellationToken.None);
        await f.Service.RecordOutcomeAsync(rows["B"].Id, applied: false, "Coolify said 500.", CancellationToken.None);

        var a = await f.Db.RemovalProposals.SingleAsync(r => r.Subject == "A");
        Assert.Equal(RemovalStatusValues.Applied, a.Status);
        Assert.Equal("Removed A.", a.Outcome);
        Assert.Equal(f.Clock.GetUtcNow(), a.AppliedAt);
        Assert.Equal(RemovalStatusValues.Failed, (await f.Db.RemovalProposals.SingleAsync(r => r.Subject == "B")).Status);
    }

    [Fact]
    public async Task RecordOutcome_OnARemovalNobodyApproved_Throws_AndChangesNothing()
    {
        await using var f = await Fixture.CreateAsync();
        var row = (await f.Service.SyncAsync(f.ProjectId, RemovalKind.EnvKey, f.TargetA,
            [EnvKey(f.TargetA, "A")], CancellationToken.None))["A"];

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            f.Service.RecordOutcomeAsync(row.Id, applied: true, "Removed A.", CancellationToken.None));

        Assert.Equal(RemovalStatusValues.Proposed, (await f.Db.RemovalProposals.SingleAsync()).Status);
    }

    [Fact]
    public async Task Sync_CandidateOfAnotherScope_Throws()
    {
        await using var f = await Fixture.CreateAsync();

        await Assert.ThrowsAsync<ArgumentException>(() => f.Service.SyncAsync(f.ProjectId, RemovalKind.EnvKey, f.TargetA,
            [EnvKey(f.TargetB, "A")], CancellationToken.None));
    }

    [Fact]
    public async Task DeletingATarget_DeletesItsProposals_InsteadOfMovingThemToTheProjectWideScope()
    {
        await using var f = await Fixture.CreateAsync();
        f.Db.DeployTargets.Add(new DeployTarget { Id = f.TargetA, ProjectId = f.ProjectId, CredentialId = Guid.NewGuid() });
        await f.Db.SaveChangesAsync();
        var rows = await f.Service.SyncAsync(f.ProjectId, RemovalKind.EnvKey, f.TargetA,
            [EnvKey(f.TargetA, "OLD_KEY")], CancellationToken.None);
        await f.Service.ApproveAsync(f.ProjectId, rows["OLD_KEY"].Id, f.UserId, CancellationToken.None);

        f.Db.DeployTargets.Remove(await f.Db.DeployTargets.SingleAsync(t => t.Id == f.TargetA));
        await f.Db.SaveChangesAsync();

        Assert.Empty(await f.Db.RemovalProposals.ToListAsync());
        Assert.Empty(await f.Service.ApprovedAsync(f.ProjectId, RemovalKind.EnvKey, null, CancellationToken.None));
    }

    private static RemovalCandidate EnvKey(Guid? targetId, string key, string reason = "DeployAt no longer binds this key.") =>
        new(RemovalKind.EnvKey, targetId, null, key, reason);

    private sealed class Fixture : IAsyncDisposable
    {
        private Fixture(DeployAIDbContext db) => Db = db;

        public DeployAIDbContext Db { get; }
        public ManualClock Clock { get; } = new(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));
        public Guid ProjectId { get; } = Guid.NewGuid();
        public Guid UserId { get; } = Guid.NewGuid();
        public Guid TargetA { get; } = Guid.NewGuid();
        public Guid TargetB { get; } = Guid.NewGuid();
        public RemovalConsentService Service => new(Db, Clock);

        public static Task<Fixture> CreateAsync()
        {
            var db = new DeployAIDbContext(new DbContextOptionsBuilder<DeployAIDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options);
            return Task.FromResult(new Fixture(db));
        }

        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }
}
