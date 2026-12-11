using DeployAI.Api.Services;
using DeployAI.Api.Services.Checks;
using DeployAI.Api.Services.Platform;
using DeployAI.Core.Deployments;
using DeployAI.Core.Providers;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Email;
using DeployAI.Infrastructure.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace DeployAI.Tests.Integration;

/// <summary>
/// The isolation check through the real sweep (plan item 6.8): runner, recorder, ledger and both
/// notification paths in their production wiring, with only the Coolify probe, the token and the mail
/// server faked.
/// </summary>
/// <remarks>
/// What the unit tests cannot show: that a breach found on the hourly sweep reaches the operator once and
/// only once, never reaches the user whose app ran the probe, and leaves nothing in the stored history
/// that names the other tenant.
/// </remarks>
public class PlatformIsolationSweepTests
{
    private const string OperatorAddress = "ops@deployat.example";
    private const string UserAddress = "me@example.com";
    private const string TheirDb = "db-theirs";

    [Fact]
    public async Task ABreach_EmailsTheOperatorOnce_NeverTheUser_AndStoresNoOtherTenantName()
    {
        var harness = await Harness.CreateAsync();

        harness.Outcome = new IsolationProbeResult(IsolationProbeOutcome.Reached, "connected");
        await harness.SweepAsync();
        await harness.SweepAsync();

        Assert.Single(harness.SentTo(OperatorAddress));
        Assert.Contains(TheirDb, harness.SentTo(OperatorAddress)[0].Body, StringComparison.Ordinal);
        Assert.Empty(harness.SentTo(UserAddress));

        await using var db = harness.NewContext();
        var state = await db.ProjectCheckStates.AsNoTracking()
            .SingleAsync(s => s.CheckId == PlatformIsolationCheck.CheckId);
        Assert.Equal(VerificationCheckStatus.Failed, state.Status);
        Assert.DoesNotContain(TheirDb, state.Message, StringComparison.Ordinal);
        Assert.All(await db.ProjectVerificationCheckResults.AsNoTracking().ToListAsync(),
            r => Assert.DoesNotContain(TheirDb, r.Message, StringComparison.Ordinal));

        harness.Outcome = new IsolationProbeResult(IsolationProbeOutcome.NotReached, "unresolved");
        await harness.SweepAsync();

        Assert.Equal(2, harness.SentTo(OperatorAddress).Count);
        Assert.Empty(harness.SentTo(UserAddress));
    }

    private sealed class Harness
    {
        private readonly string _databaseName = Guid.NewGuid().ToString();
        private readonly List<(string To, string Subject, string Body)> _sent = [];
        private ServiceProvider _services = null!;

        public IsolationProbeResult Outcome { get; set; } = new(IsolationProbeOutcome.NotReached, "unresolved");

        public IReadOnlyList<(string To, string Subject, string Body)> SentTo(string address)
        {
            lock (_sent)
            {
                return _sent.Where(s => s.To == address).ToList();
            }
        }

        public DeployAIDbContext NewContext() =>
            new(new DbContextOptionsBuilder<DeployAIDbContext>().UseInMemoryDatabase(_databaseName).Options);

        public Task SweepAsync() =>
            _services.GetRequiredService<IFleetVerificationService>()
                .SweepAsync(null, VerificationRunTriggers.Scheduled, CancellationToken.None);

        public static async Task<Harness> CreateAsync()
        {
            var harness = new Harness();
            var projectId = await harness.SeedAsync();
            harness.Build(DueHour(projectId));
            return harness;
        }

        private async Task<Guid> SeedAsync()
        {
            await using var db = NewContext();
            var me = new User { Id = Guid.NewGuid(), GitHubLogin = "me", Email = UserAddress };
            var them = new User { Id = Guid.NewGuid(), GitHubLogin = "them", Email = "them@example.com" };
            var credential = new ProviderCredential
            {
                Id = Guid.NewGuid(), UserId = me.Id, ProviderName = "coolify", Label = "DeployAt", IsPlatform = true
            };
            var project = new Project { Id = Guid.NewGuid(), UserId = me.Id, Name = "mine", GitHubRepoFullName = "me/mine" };

            db.Users.AddRange(me, them);
            db.ProviderCredentials.Add(credential);
            db.Projects.Add(project);
            db.DeployTargets.Add(new DeployTarget
            {
                Id = Guid.NewGuid(),
                ProjectId = project.Id,
                ProviderName = "coolify",
                CredentialId = credential.Id,
                ProviderProjectId = "app-mine",
                CoolifyServerUuid = "srv-shared",
                ConfigJson = """{"role":"server"}"""
            });
            db.PlatformApplications.AddRange(
                new PlatformApplication { Id = Guid.NewGuid(), UserId = me.Id, ApplicationUuid = "app-mine" },
                new PlatformApplication { Id = Guid.NewGuid(), UserId = them.Id, ApplicationUuid = TheirDb });
            await db.SaveChangesAsync();
            return project.Id;
        }

        private void Build(DateTimeOffset now)
        {
            var probe = new Mock<IProviderIsolationProbe>();
            probe.Setup(p => p.ReadCanaryAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((ProviderCredentials _, string id, CancellationToken _) =>
                    new IsolationCanaryRead(LiveReadState.Found, null, new IsolationCanary(id, 5432), "srv-shared"));
            probe.Setup(p => p.ProbeAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<IsolationCanary>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => Outcome);
            var factory = new Mock<IProviderFactory>();
            factory.Setup(f => f.GetProvider("coolify")).Returns(probe.As<IDeploymentProvider>().Object);

            var tokens = new Mock<IProviderCredentialTokenService>();
            tokens.Setup(t => t.GetTokenAsync(It.IsAny<ProviderCredential>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync("token");

            var email = new Mock<IEmailSender>();
            email.Setup(e => e.SendAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Callback((string to, string subject, string body, CancellationToken _) =>
                {
                    lock (_sent)
                    {
                        _sent.Add((to, subject, body));
                    }
                })
                .Returns(Task.CompletedTask);

            var services = new ServiceCollection();
            services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
            services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
            services.AddDbContext<DeployAIDbContext>(o => o.UseInMemoryDatabase(_databaseName));
            services.Configure<FleetVerificationOptions>(o => o.PerProjectTimeoutSeconds = 30);
            services.Configure<PlatformOptions>(o => o.OperatorEmail = OperatorAddress);
            services.Configure<AppOptions>(_ => { });
            services.AddSingleton<TimeProvider>(new FixedClock(now));
            services.AddSingleton(factory.Object);
            services.AddSingleton(tokens.Object);
            services.AddSingleton(email.Object);
            services.AddScoped<IProjectVerificationRecorder, ProjectVerificationRecorder>();
            services.AddScoped<IProjectVerificationService, ProjectVerificationService>();
            services.AddScoped<IProjectCheckContributor, PlatformIsolationCheck>();
            services.AddScoped<IProjectSweepRunner, ProjectSweepRunner>();
            services.AddSingleton<IFleetVerificationService, FleetVerificationService>();
            services.AddScoped<IFleetHealthNotificationService, FleetHealthNotificationService>();
            services.AddScoped<IPlatformOperatorAlerts, PlatformOperatorAlerts>();
            _services = services.BuildServiceProvider();
        }

        private static DateTimeOffset DueHour(Guid projectId)
        {
            var start = new DateTimeOffset(2026, 12, 11, 0, 30, 0, TimeSpan.Zero);
            return Enumerable.Range(0, 24).Select(h => start.AddHours(h))
                .First(at => PlatformIsolationCheck.IsDue(projectId, at, new FleetVerificationOptions().IsolationProbeIntervalHours));
        }
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
