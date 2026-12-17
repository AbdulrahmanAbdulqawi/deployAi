using DeployAI.Api.Services.AppModel;
using DeployAI.Core.AppSpec;
using DeployAI.Core.Providers;
using DeployAI.Data;
using DeployAI.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace DeployAI.Tests.Services.AppModel;

/// <summary>
/// <see cref="CronTaskSync"/> (plan item 3.15): a project's confirmed cron services become scheduled
/// tasks on the app that runs their code, wrapped so a run never overlaps the one before it; an
/// unconfirmed one is not desired, so a task DeployAt made for it earlier is removed; and nothing a
/// provider does makes the sync throw.
/// </summary>
public class CronTaskSyncTests
{
    private static readonly ProviderCredentials Credentials = new("coolify-token");

    [Fact]
    public async Task DesiredSet_IsTheConfirmedCronsOfTheOwnersUnit_EachWrapped()
    {
        await using var f = await Fixture.CreateAsync();
        f.AddCron("nightly", "api", "node jobs/nightly.js", "0 3 * * *", confirmed: true);
        f.AddCron("hourly", "api", "node jobs/hourly.js", "0 * * * *", confirmed: true);
        f.AddCron("unconfirmed", "api", "node jobs/x.js", "*/5 * * * *", confirmed: false);
        f.AddCron("elsewhere", "client", "node jobs/y.js", "0 1 * * *", confirmed: true);
        await f.Db.SaveChangesAsync();

        await f.Sync().SyncAsync(f.Project, f.Owner, Credentials, CancellationToken.None);

        var call = Assert.Single(f.SyncCalls);
        Assert.Equal(f.Owner.ProviderProjectId, call.ApplicationId);
        Assert.Same(Credentials, call.Credentials);
        Assert.Equal(["deployat-hourly", "deployat-nightly"], call.Desired.Select(d => d.Name).OrderBy(n => n));
        var nightly = call.Desired.Single(d => d.Name == "deployat-nightly");
        Assert.Equal(CronCommandWrapper.Wrap("nightly", "node jobs/nightly.js", 300), nightly.Command);
        Assert.Equal("0 3 * * *", nightly.Frequency);
        Assert.Equal(300, nightly.TimeoutSeconds);
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("", null)]
    public async Task NullAndEmptyUnitPath_BothMeanTheRoot(string? ownerUnit, string? cronUnit)
    {
        await using var f = await Fixture.CreateAsync(ownerUnit);
        f.AddCron("nightly", cronUnit, "php artisan schedule:run", "0 3 * * *", confirmed: true);
        await f.Db.SaveChangesAsync();

        await f.Sync().SyncAsync(f.Project, f.Owner, Credentials, CancellationToken.None);

        Assert.Equal("deployat-nightly", Assert.Single(Assert.Single(f.SyncCalls).Desired).Name);
    }

    [Fact]
    public async Task Lines_OnePerChange_UnchangedCollapsed_AndAnUnconfirmedRemovalSaysSo()
    {
        await using var f = await Fixture.CreateAsync();
        f.AddCron("nightly", "api", "node a.js", "0 3 * * *", confirmed: true);
        f.AddCron("hourly", "api", "node b.js", "0 * * * *", confirmed: true);
        f.AddCron("weekly", "api", "node c.js", "0 0 * * 0", confirmed: true);
        f.AddCron("daily", "api", "node d.js", "0 4 * * *", confirmed: true);
        f.AddCron("paused", "api", "node e.js", "*/5 * * * *", confirmed: false);
        await f.Db.SaveChangesAsync();
        f.Result = new ScheduledTaskSyncResult(
        [
            ("deployat-nightly", ScheduledTaskChange.Created, null),
            ("deployat-hourly", ScheduledTaskChange.Updated, null),
            ("deployat-weekly", ScheduledTaskChange.Unchanged, null),
            ("deployat-daily", ScheduledTaskChange.Unchanged, null),
            ("deployat-paused", ScheduledTaskChange.Removed, null),
            ("deployat-gone", ScheduledTaskChange.Removed, null)
        ]);

        var result = await f.Sync().SyncAsync(f.Project, f.Owner, Credentials, CancellationToken.None);

        Assert.Contains("Scheduled cron job 'nightly' (0 3 * * *)", result.LogLines);
        Assert.Contains("Updated cron job 'hourly' (0 * * * *)", result.LogLines);
        Assert.Single(result.LogLines, l => l.Contains("unchanged") && l.Contains("weekly") && l.Contains("daily"));
        Assert.Single(result.LogLines, l => l.StartsWith("Removed cron job 'paused'") && l.Contains("unconfirmed"));
        Assert.Single(result.LogLines, l => l.StartsWith("Removed cron job 'gone'") && !l.Contains("unconfirmed"));
        Assert.Equal(5, result.LogLines.Count);
    }

    [Fact]
    public async Task ACronWithNoCommandOrSchedule_IsSkippedWithAReason()
    {
        await using var f = await Fixture.CreateAsync();
        f.AddCron("nocommand", "api", null, "0 3 * * *", confirmed: true);
        f.AddCron("noschedule", "api", "node a.js", " ", confirmed: true);
        await f.Db.SaveChangesAsync();

        var result = await f.Sync().SyncAsync(f.Project, f.Owner, Credentials, CancellationToken.None);

        Assert.Empty(Assert.Single(f.SyncCalls).Desired);
        Assert.Single(result.LogLines, l => l.StartsWith("Cron job 'nocommand' was not scheduled") && l.Contains("command"));
        Assert.Single(result.LogLines, l => l.StartsWith("Cron job 'noschedule' was not scheduled") && l.Contains("schedule"));
    }

    [Fact]
    public async Task AnOwnerWhoseProviderRunsNoScheduledTasks_IsSkippedWithThePlainLine()
    {
        await using var f = await Fixture.CreateAsync(supportsTasks: false);
        f.AddCron("nightly", "api", "node a.js", "0 3 * * *", confirmed: true);
        await f.Db.SaveChangesAsync();

        var result = await f.Sync().SyncAsync(f.Project, f.Owner, Credentials, CancellationToken.None);

        Assert.Equal(["Cron job 'nightly' was not scheduled: cron jobs run only on Coolify so far."], result.LogLines);
    }

    [Fact]
    public async Task AProviderThatThrows_CostsOneLine_WithNoSecret_AndNoException()
    {
        await using var f = await Fixture.CreateAsync();
        f.AddCron("nightly", "api", "node a.js", "0 3 * * *", confirmed: true);
        f.AddCron("hourly", "api", "node b.js", "0 * * * *", confirmed: true);
        await f.Db.SaveChangesAsync();
        f.Throws = new HttpRequestException("401 for token coolify-token");

        var result = await f.Sync().SyncAsync(f.Project, f.Owner, Credentials, CancellationToken.None);

        var line = Assert.Single(result.LogLines);
        Assert.Contains("could not schedule", line, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("coolify-token", line);
    }

    [Fact]
    public async Task AFailedTask_IsNamedWithTheProvidersReason()
    {
        await using var f = await Fixture.CreateAsync();
        f.AddCron("nightly", "api", "node a.js", "0 3 * * *", confirmed: true);
        await f.Db.SaveChangesAsync();
        f.Result = new ScheduledTaskSyncResult([("deployat-nightly", ScheduledTaskChange.Failed, "Coolify refused the schedule")]);

        var result = await f.Sync().SyncAsync(f.Project, f.Owner, Credentials, CancellationToken.None);

        var line = Assert.Single(result.LogLines);
        Assert.Contains("nightly", line);
        Assert.Contains("Coolify refused the schedule", line);
    }

    [Fact]
    public async Task NothingToDo_WritesNoLine()
    {
        await using var f = await Fixture.CreateAsync();
        await f.Db.SaveChangesAsync();

        var result = await f.Sync().SyncAsync(f.Project, f.Owner, Credentials, CancellationToken.None);

        // Still asked, with nothing desired, so a task left from a cron since deleted is removed.
        Assert.Empty(Assert.Single(f.SyncCalls).Desired);
        Assert.Empty(result.LogLines);
    }

    [Fact]
    public async Task AnAppNotCreatedYet_IsOneCouldNotLine_AndNothingIsSynced()
    {
        await using var f = await Fixture.CreateAsync();
        f.AddCron("nightly", "api", "node a.js", "0 3 * * *", confirmed: true);
        f.Owner.ProviderProjectId = null;
        await f.Db.SaveChangesAsync();

        var result = await f.Sync().SyncAsync(f.Project, f.Owner, Credentials, CancellationToken.None);

        var line = Assert.Single(result.LogLines);
        Assert.Contains("could not schedule", line, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(f.SyncCalls);
    }

    [Fact]
    public async Task AnOwnerWhoseServiceIsUnknown_WithCrons_SyncsNothingRatherThanRemovingEveryTask()
    {
        await using var f = await Fixture.CreateAsync();
        f.AddCron("nightly", "api", "node a.js", "0 3 * * *", confirmed: true);
        f.Owner.ServiceId = null;
        await f.Db.SaveChangesAsync();

        var result = await f.Sync().SyncAsync(f.Project, f.Owner, Credentials, CancellationToken.None);

        var line = Assert.Single(result.LogLines);
        Assert.Contains("could not schedule", line, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(f.SyncCalls);
    }

    [Fact]
    public async Task AnOwnerWhoseServiceIsUnknown_WithNoCrons_StillRemovesWhatIsLeftOver()
    {
        await using var f = await Fixture.CreateAsync();
        f.Owner.ServiceId = null;
        await f.Db.SaveChangesAsync();
        f.Result = new ScheduledTaskSyncResult([("deployat-old", ScheduledTaskChange.Removed, null)]);

        var result = await f.Sync().SyncAsync(f.Project, f.Owner, Credentials, CancellationToken.None);

        Assert.Empty(Assert.Single(f.SyncCalls).Desired);
        Assert.Single(result.LogLines, l => l.Contains("Removed cron job 'old'"));
    }

    private sealed record SyncCall(ProviderCredentials Credentials, string ApplicationId, IReadOnlyList<ScheduledTaskSpec> Desired);

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly bool _supportsTasks;

        private Fixture(DeployAIDbContext db, bool supportsTasks)
        {
            Db = db;
            _supportsTasks = supportsTasks;
        }

        public DeployAIDbContext Db { get; }
        public Project Project { get; private set; } = null!;
        public DeployTarget Owner { get; private set; } = null!;
        public List<SyncCall> SyncCalls { get; } = [];
        public ScheduledTaskSyncResult Result { get; set; } = new([]);
        public Exception? Throws { get; set; }

        public static async Task<Fixture> CreateAsync(string? ownerUnit = "api", bool supportsTasks = true)
        {
            var db = new DeployAIDbContext(new DbContextOptionsBuilder<DeployAIDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options);
            var f = new Fixture(db, supportsTasks);
            var now = DateTimeOffset.UtcNow;
            f.Project = new Project
            {
                Id = Guid.NewGuid(), UserId = Guid.NewGuid(), Name = "Shop", GitHubRepoFullName = "acme/shop",
                DefaultBranch = "main", CreatedAt = now, UpdatedAt = now
            };
            var api = new Service
            {
                Id = Guid.NewGuid(), ProjectId = f.Project.Id, Name = "api", Kind = ServiceKindValues.Web,
                Origin = Service.Origins.Target, UnitPath = ownerUnit, ConfirmedAt = now, CreatedAt = now, UpdatedAt = now
            };
            f.Owner = new DeployTarget
            {
                Id = Guid.NewGuid(), ProjectId = f.Project.Id, ProviderName = "coolify", CredentialId = Guid.NewGuid(),
                ProviderProjectId = "app-uuid-1", ConfigJson = """{"role":"server"}""", ServiceId = api.Id, CreatedAt = now
            };
            db.Projects.Add(f.Project);
            db.Services.Add(api);
            db.DeployTargets.Add(f.Owner);
            await db.SaveChangesAsync();
            return f;
        }

        public void AddCron(string name, string? unit, string? command, string? schedule, bool confirmed)
        {
            var now = DateTimeOffset.UtcNow;
            Db.Services.Add(new Service
            {
                Id = Guid.NewGuid(), ProjectId = Project.Id, Name = name, Kind = ServiceKindValues.Cron,
                Origin = Service.Origins.Declared, UnitPath = unit, ProcessName = name, StartCommand = command,
                CronSchedule = schedule, ConfirmedAt = confirmed ? now : null, CreatedAt = now, UpdatedAt = now
            });
        }

        public CronTaskSync Sync()
        {
            var provider = new Mock<IDeploymentProvider>();
            if (_supportsTasks)
            {
                provider.As<IProviderScheduledTasks>()
                    .Setup(p => p.SyncAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(),
                        It.IsAny<IReadOnlyList<ScheduledTaskSpec>>(), It.IsAny<CancellationToken>()))
                    .Returns((ProviderCredentials c, string app, IReadOnlyList<ScheduledTaskSpec> desired, CancellationToken _) =>
                    {
                        SyncCalls.Add(new SyncCall(c, app, desired.ToList()));
                        return Throws is null ? Task.FromResult(Result) : Task.FromException<ScheduledTaskSyncResult>(Throws);
                    });
            }

            var factory = new Mock<IProviderFactory>();
            factory.Setup(p => p.GetProvider("coolify")).Returns(provider.Object);
            return new CronTaskSync(Db, factory.Object, NullLogger<CronTaskSync>.Instance);
        }

        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }
}
