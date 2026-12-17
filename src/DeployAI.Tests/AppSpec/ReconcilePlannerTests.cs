using DeployAI.Core.AppSpec;
using DeployAI.Core.Providers;
using Xunit;

namespace DeployAI.Tests.AppSpec;

public class ReconcilePlannerTests
{
    private static readonly KnownPlacement Placement = new("proj-1", "env-1");

    private static DesiredInstance Instance(
        string name,
        ServiceKind kind,
        string? appId = null,
        string? template = "app-web",
        bool confirmed = true,
        bool orphaned = false,
        string? health = null,
        string? start = null) =>
        new(name, kind, appId, template, start, confirmed, orphaned, health);

    private static LiveApplication App(string id, LiveReadState state = LiveReadState.Found, string? reason = null) =>
        new(id, state, reason, [], null, null, "proj-1", "env-1", null, null);

    private static ProviderLiveState Live(params LiveApplication[] apps) => new(apps, []);

    private static ReconcilePlan Plan(KnownPlacement? placement, ProviderLiveState live, params DesiredInstance[] instances) =>
        ReconcilePlanner.Plan(new ReconcileRequest("production", placement, instances), live);

    [Fact]
    public void EnsureEnvironment_ComesFirst_WhenPlacementIsKnown()
    {
        var plan = Plan(Placement, Live(App("app-api")), Instance("api", ServiceKind.Web, appId: "app-api"));

        var first = Assert.IsType<ReconcileAction.EnsureEnvironment>(plan.Actions[0]);
        Assert.Equal("proj-1", first.ProjectUuid);
        Assert.Equal("production", first.Name);
    }

    [Fact]
    public void NoPlacementAndNoTemplate_EmitsNoteInsteadOfEnsureEnvironment()
    {
        var plan = Plan(null, Live(), Instance("api", ServiceKind.Web, template: null));

        Assert.DoesNotContain(plan.Actions, a => a is ReconcileAction.EnsureEnvironment);
        Assert.Contains(plan.Actions, a => a is ReconcileAction.Note n && n.Text.Contains("production"));
        Assert.DoesNotContain(plan.Actions, a => a is ReconcileAction.CreateApplication);
    }

    [Theory]
    [InlineData(ServiceKind.Worker)]
    [InlineData(ServiceKind.Private)]
    [InlineData(ServiceKind.Web)]
    public void ConfirmedWithTemplateAndNoInstance_CreatesApplication(ServiceKind kind)
    {
        var plan = Plan(Placement, Live(), Instance("jobs", kind, start: "node worker.js"));

        var create = Assert.Single(plan.Actions.OfType<ReconcileAction.CreateApplication>());
        Assert.Equal("jobs", create.ServiceName);
        Assert.Equal(kind, create.Kind);
        Assert.Equal("app-web", create.TemplateApplicationId);
        Assert.Equal("node worker.js", create.StartCommand);
    }

    [Fact]
    public void NotConfirmed_EmitsNote_AndCreatesNothing()
    {
        var plan = Plan(Placement, Live(), Instance("jobs", ServiceKind.Worker, confirmed: false));

        Assert.DoesNotContain(plan.Actions, a => a is ReconcileAction.CreateApplication);
        Assert.Contains(plan.Actions, a => a is ReconcileAction.Note n
            && n.Text == "'jobs' is declared but not confirmed; confirm it in Settings to run it");
    }

    [Fact]
    public void Cron_NeverGetsAnInstance()
    {
        var plan = Plan(Placement, Live(App("app-cron")),
            Instance("nightly", ServiceKind.Cron),
            Instance("nightly-2", ServiceKind.Cron, appId: "app-cron"));

        Assert.DoesNotContain(plan.Actions, a => a is ReconcileAction.CreateApplication
            or ReconcileAction.ApplyKindSettings or ReconcileAction.DeleteApplication);
    }

    [Theory]
    [InlineData(ServiceKind.Private)]
    [InlineData(ServiceKind.Worker)]
    public void PrivateAndWorker_RemoveDomains(ServiceKind kind)
    {
        var plan = Plan(Placement, Live(App("app-1")), Instance("svc", kind, appId: "app-1"));

        var apply = Assert.Single(plan.Actions.OfType<ReconcileAction.ApplyKindSettings>());
        Assert.True(apply.RemoveDomains);
        Assert.Equal("app-1", apply.ApplicationId);
    }

    [Theory]
    [InlineData(ServiceKind.Web)]
    [InlineData(ServiceKind.Static)]
    [InlineData(ServiceKind.Private)]
    public void WebStaticPrivate_LeaveHealthToTheReleaseGate(ServiceKind kind)
    {
        var plan = Plan(Placement, Live(App("app-1")), Instance("svc", kind, appId: "app-1", health: "true"));

        var apply = Assert.Single(plan.Actions.OfType<ReconcileAction.ApplyKindSettings>());
        Assert.IsType<KindHealth.Unchanged>(apply.Health);
        Assert.Equal(kind == ServiceKind.Private, apply.RemoveDomains);
    }

    [Fact]
    public void Worker_WithAllowedHealthCommand_ChecksByCommand()
    {
        var plan = Plan(Placement, Live(App("app-1")), Instance("jobs", ServiceKind.Worker, appId: "app-1", health: "pgrep -f worker"));

        var apply = Assert.Single(plan.Actions.OfType<ReconcileAction.ApplyKindSettings>());
        Assert.Equal("pgrep -f worker", Assert.IsType<KindHealth.Command>(apply.Health).Text);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("pgrep worker; rm -rf /")]
    [InlineData("pgrep worker && true")]
    [InlineData("pgrep worker | head")]
    [InlineData("echo $(id)")]
    [InlineData("echo `id`")]
    [InlineData("cat > /tmp/x")]
    [InlineData("cat < /etc/passwd")]
    [InlineData("pgrep\nworker")]
    public void Worker_WithoutAnAllowedHealthCommand_TurnsHealthOff(string? health)
    {
        var plan = Plan(Placement, Live(App("app-1")), Instance("jobs", ServiceKind.Worker, appId: "app-1", health: health));

        var apply = Assert.Single(plan.Actions.OfType<ReconcileAction.ApplyKindSettings>());
        var off = Assert.IsType<KindHealth.Off>(apply.Health);
        Assert.Equal(
            "a worker listens on nothing, so there is nothing to check; DeployAt reads its runtime log after the deploy instead",
            off.Reason);
    }

    [Fact]
    public void CommandHealthCheck_RejectsOverlongCommands()
    {
        Assert.True(CommandHealthCheck.IsAllowed(new string('a', 255)));
        Assert.False(CommandHealthCheck.IsAllowed(new string('a', 256)));
        Assert.False(CommandHealthCheck.IsAllowed("   "));
    }

    [Fact]
    public void LiveNotFound_WithTemplate_Recreates()
    {
        var plan = Plan(Placement, Live(App("app-gone", LiveReadState.NotFound)),
            Instance("jobs", ServiceKind.Worker, appId: "app-gone"));

        Assert.Single(plan.Actions.OfType<ReconcileAction.CreateApplication>());
        Assert.DoesNotContain(plan.Actions, a => a is ReconcileAction.ApplyKindSettings);
    }

    [Fact]
    public void LiveNotFound_WithoutTemplate_EmitsNote()
    {
        var plan = Plan(Placement, Live(App("app-gone", LiveReadState.NotFound)),
            Instance("jobs", ServiceKind.Worker, appId: "app-gone", template: null));

        Assert.DoesNotContain(plan.Actions, a => a is ReconcileAction.CreateApplication);
        Assert.Contains(plan.Actions, a => a is ReconcileAction.Note n && n.Text.Contains("'jobs'"));
    }

    [Fact]
    public void BlindRead_NeverCreates_AndSaysWhy()
    {
        var plan = Plan(Placement, Live(App("app-1", LiveReadState.CouldNotRead, "timed out")),
            Instance("jobs", ServiceKind.Worker, appId: "app-1"));

        Assert.DoesNotContain(plan.Actions, a => a is ReconcileAction.CreateApplication
            or ReconcileAction.ApplyKindSettings or ReconcileAction.DeleteApplication);
        Assert.Contains(plan.Actions, a => a is ReconcileAction.Note n && n.Text.Contains("timed out"));
    }

    [Fact]
    public void AppMissingFromLiveState_IsTreatedAsABlindRead()
    {
        var plan = Plan(Placement, Live(), Instance("jobs", ServiceKind.Worker, appId: "app-unasked"));

        Assert.DoesNotContain(plan.Actions, a => a is ReconcileAction.CreateApplication);
        Assert.Contains(plan.Actions, a => a is ReconcileAction.Note n && n.Text.Contains("'jobs'"));
    }

    [Fact]
    public void Orphan_WithApplication_IsAConsentOnlyDelete()
    {
        var plan = Plan(Placement, Live(App("app-old")),
            Instance("old-worker", ServiceKind.Worker, appId: "app-old", orphaned: true));

        var delete = Assert.Single(plan.Actions.OfType<ReconcileAction.DeleteApplication>());
        Assert.True(delete.RequiresConsent);
        Assert.Equal("app-old", delete.ApplicationId);
        Assert.DoesNotContain(plan.Actions, a => a is ReconcileAction.ApplyKindSettings);
        Assert.Contains(
            "Would remove 'old-worker' (no longer declared) — waiting for your go-ahead.",
            plan.Describe());
    }

    [Fact]
    public void Orphan_WhoseApplicationWasNeverRead_GetsANote_NotADelete()
    {
        var plan = Plan(Placement, Live(),
            Instance("old-worker", ServiceKind.Worker, appId: "app-unasked", orphaned: true));

        Assert.DoesNotContain(plan.Actions, a => a is ReconcileAction.DeleteApplication);
        Assert.Contains(plan.Actions, a => a is ReconcileAction.Note n && n.Text.Contains("'old-worker'"));
    }

    [Fact]
    public void NothingButAnOrphan_IsEverDeleted()
    {
        var plan = Plan(Placement, Live(App("a"), App("b", LiveReadState.NotFound), App("c", LiveReadState.CouldNotRead)),
            Instance("one", ServiceKind.Web, appId: "a"),
            Instance("two", ServiceKind.Worker, appId: "b"),
            Instance("three", ServiceKind.Private, appId: "c"),
            Instance("four", ServiceKind.Worker, appId: "a", confirmed: false),
            Instance("five", ServiceKind.Cron, appId: "a"),
            Instance("six", ServiceKind.Worker, orphaned: true),
            Instance("seven", ServiceKind.Worker, appId: "b", orphaned: true),
            Instance("eight", ServiceKind.Cron, appId: "a", orphaned: true));

        Assert.DoesNotContain(plan.Actions, a => a is ReconcileAction.DeleteApplication);
    }

    [Fact]
    public void Describe_GivesOneLinePerAction()
    {
        var plan = Plan(Placement, Live(App("app-1")),
            Instance("jobs", ServiceKind.Worker, appId: "app-1"),
            Instance("new", ServiceKind.Private));

        var lines = plan.Describe();
        Assert.Equal(plan.Actions.Count, lines.Count);
        Assert.All(lines, l => Assert.DoesNotContain('\n', l));
        Assert.True(plan.Actions.Count >= 3);
    }
}
