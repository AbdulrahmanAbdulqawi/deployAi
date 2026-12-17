using DeployAI.Api.Services.AppModel;
using DeployAI.Core.AppSpec;
using DeployAI.Core.Deployments.Generation;
using DeployAI.Data.Entities;
using Xunit;

namespace DeployAI.Tests.Services.AppModel;

/// <summary>
/// <see cref="WorkerStages"/> (plan item 3.33): the workers whose stages go into a server's generated
/// Dockerfile are exactly the ones the reconcile creates from that server -- same unit, a command, and
/// either made from a target or confirmed. Crons get no stage: they run inside the owning app.
/// </summary>
public class WorkerStagesTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 0, 0, 0, TimeSpan.Zero);

    private static Service Server(string? unitPath = "src/Api") => new()
    {
        Id = Guid.NewGuid(),
        Name = "api",
        Kind = ServiceKindValues.Web,
        UnitPath = unitPath,
        Origin = Service.Origins.Target,
        ConfirmedAt = Now
    };

    private static Service Worker(
        string name,
        string? unitPath = "src/Api",
        string? command = "dotnet Api.dll --worker",
        string origin = Service.Origins.Declared,
        bool confirmed = true,
        string kind = ServiceKindValues.Worker) => new()
    {
        Id = Guid.NewGuid(),
        Name = name,
        Kind = kind,
        UnitPath = unitPath,
        StartCommand = command,
        Origin = origin,
        ConfirmedAt = confirmed ? Now : null
    };

    [Fact]
    public void AConfirmedWorkerOnTheServersUnit_GetsAStage_WithItsCommand()
    {
        var server = Server();

        var stages = WorkerStages.For(server, [server, Worker("mailer")]);

        var stage = Assert.Single(stages);
        Assert.Equal(new DockerfileProcessStages.ProcessStage("mailer", "dotnet Api.dll --worker"), stage);
    }

    [Fact]
    public void AWorkerOnAnotherUnit_IsNotThisServers()
    {
        var server = Server();

        Assert.Empty(WorkerStages.For(server, [server, Worker("other", unitPath: "src/Other")]));
    }

    [Fact]
    public void AnUnconfirmedDeclaredWorker_GetsNoStage_ButOneMadeFromATargetDoes()
    {
        var server = Server();

        var stages = WorkerStages.For(server,
        [
            server,
            Worker("declared", confirmed: false),
            Worker("from-target", origin: Service.Origins.Target, confirmed: false)
        ]);

        Assert.Equal(["from-target"], stages.Select(s => s.ServiceName));
    }

    [Fact]
    public void ACron_GetsNoStage_BecauseItRunsInsideTheOwningApp()
    {
        var server = Server();

        Assert.Empty(WorkerStages.For(server, [server, Worker("nightly", kind: ServiceKindValues.Cron)]));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void AWorkerWithNoCommand_GetsNoStage(string? command)
    {
        var server = Server();

        Assert.Empty(WorkerStages.For(server, [server, Worker("mailer", command: command)]));
    }

    [Fact]
    public void Stages_AreOrderedByName()
    {
        var server = Server();

        var stages = WorkerStages.For(server, [server, Worker("zeta"), Worker("Alpha"), Worker("beta")]);

        Assert.Equal(["Alpha", "beta", "zeta"], stages.Select(s => s.ServiceName));
    }

    [Fact]
    public void NoServerService_OrNoUnit_GivesNoStages()
    {
        var unbound = Server(unitPath: null);

        Assert.Empty(WorkerStages.For(null, [Worker("mailer")]));
        Assert.Empty(WorkerStages.For(unbound, [unbound, Worker("mailer", unitPath: null)]));
    }
}
